using System.Collections.Generic;
using UnityEngine;
using System;
using System.IO;
using System.Linq;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.VM;
using Poltergeist.Wallet;
using PhantasmaPhoenix.Core.Extensions;
using Newtonsoft.Json.Linq;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.RPC.Types;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.NFT;
using PhantasmaPhoenix.NFT.Extensions;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Unity.Core.Logging;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Numerics;

namespace Poltergeist
{
    public partial class AccountManager
    {
        // The size of one page. The node accepts a page of 1 to 100 items and refuses anything
        // outside that range, so 100 is the smallest number of requests it will serve.
        private const uint AccountPageSize = 100;

        // The largest number of pages one fetch may read. The node moves its cursor forward on
        // every page, so this limit is only reached against an endpoint that is broken or hostile.
        // The user chooses the RPC address, so the wallet must not read without end against one.
        private const int AccountMaxPages = 200;

        public void RefreshBalances(bool force, PlatformKind platforms = PlatformKind.None, Action callback = null)
        {
            async Task ExecuteAsync()
            {
                if (!HasSelection)
                {
                    Log.WriteWarning("RefreshBalances: skipped because no account is selected.");
                    return;
                }

                var currentAccount = CurrentAccount;
                if (currentAccount.passwordProtected && string.IsNullOrEmpty(CurrentPasswordHash))
                {
                    Log.WriteWarning("RefreshBalances: skipped because current account is locked.");
                    return;
                }

                // Do not refresh while the token list is being built again, which happens after a
                // change of network. Ask for another refresh once the tokens are ready.
                // The token data, which is the decimals and the flags, is needed to read the
                // balances safely. Stop here when the token list is empty or is being rebuilt.
                var tokensReady = Tokens.GetTokens().Length > 0;
                if (!tokensReady || tokensReinitInProgress)
                {
                    ScheduleBalanceRefreshAfterTokens(force, platforms, callback);
                    if (!tokensReinitInProgress)
                    {
                        TokensReinit();
                    }

                    Log.Write("[Balances] Refresh skipped: tokens not ready, will retry after token reload.");
                    return;
                }

                var session = CaptureAccountSession();
                List<PlatformKind> platformsList;
                if (platforms == PlatformKind.None)
                    platformsList = currentAccount.platforms.Split();
                else
                    platformsList = platforms.Split();

                lock (_refreshStatus)
                {
                    RefreshStatus refreshStatus;
                    var now = DateTime.UtcNow;
                    if (_refreshStatus.ContainsKey(PlatformKind.Phantasma))
                    {
                        refreshStatus = _refreshStatus[PlatformKind.Phantasma];

                        refreshStatus.BalanceRefreshing = true;
                        refreshStatus.LastBalanceRefresh = now;
                        refreshStatus.BalanceRefreshCallback = callback;
                        refreshStatus.BalanceError = null;

                        _refreshStatus[PlatformKind.Phantasma] = refreshStatus;
                    }
                    else
                    {
                        _refreshStatus.Add(PlatformKind.Phantasma,
                            new RefreshStatus
                            {
                                BalanceRefreshing = true,
                                LastBalanceRefresh = now,
                                BalanceRefreshCallback = callback,
                                BalanceError = null,
                                HistoryRefreshing = false,
                                LastHistoryRefresh = DateTime.MinValue
                            });
                    }
                }

                Log.Write($"[Balances] RefreshBalances start force={force} currentPlatform={CurrentPlatform} targets={string.Join(',', platformsList)}"); //TODO Check if still needed once refactoring is over
                foreach (var platform in platformsList)
                {
                    BalancesRefreshStarted?.Invoke(platform);
                }

                var wif = CurrentWif;
                var keys = PhantasmaKeys.FromWIF(wif);
                var ethKeys = PhantasmaPhoenix.InteropChains.Legacy.Ethereum.EthereumKey.FromWIF(wif);
                UpdateOpenAccount();
                try
                {
                    var info = await AsyncPhantasma.FromApi<AccountInfoResult>(
                        (onSuccess, onError) => phantasmaApi.GetAccountInfo(
                            keys.Address.Text,
                            onSuccess,
                            onError,
                            timeout: WebClient.DefaultTimeout,
                            retries: NetworkRetryPolicy.Retries),
                        session.Token);

                    if (!IsSessionCurrent(session, PlatformKind.Phantasma, info?.Address))
                    {
                        return;
                    }

                    // Balances come from two separate lists, and each one is read page by page.
                    // The first list carries the token balances with their amounts. The second
                    // lists the NFT collections in which this address owns at least one item.
                    // Both are read to their last page before anything is reported. A failure half
                    // way through then shows up as an error. Otherwise the user would see a short
                    // balance list and read it as "these tokens are gone".
                    // The ids of the single NFTs are deliberately not listed here. A collection can
                    // hold millions of them. The NFT tab asks for them page by page when it needs
                    // them.
                    var fungibleBalances = await FetchFungibleBalancesAsync(keys.Address.Text, session.Token);
                    var ownedNftTokens = await FetchOwnedNftTokensAsync(keys.Address.Text, session.Token);

                    if (!IsSessionCurrent(session, PlatformKind.Phantasma, info.Address))
                    {
                        return;
                    }

                    var balanceMap = new Dictionary<string, Balance>();
                    HashSet<string> missingTokens = null;

                    foreach (var entry in fungibleBalances)
                    {
                        var token = Tokens.GetToken(entry.Symbol, PlatformKind.Phantasma);
                        var decimals = token?.Decimals ?? 8;
                        var availableAmount = ParseTokenAmount(entry.Amount, decimals);

                        if (token == null)
                        {
                            missingTokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            missingTokens.Add(entry.Symbol);
                        }

                        balanceMap[entry.Symbol] = new Balance()
                        {
                            Symbol = entry.Symbol,
                            Available = availableAmount,
                            Staked = BigInteger.Zero,
                            Claimable = BigInteger.Zero,
                            Chain = entry.Chain,
                            Decimals = decimals,
                            Burnable = token?.IsBurnable() ?? true,
                            Fungible = token?.IsFungible() ?? true
                        };

                    }

                    // Each owned NFT collection becomes one balance row; its instance count comes
                    // from the token's balance row (the amount is exact regardless of collection
                    // size, unlike the deprecated getAccount blob whose id list was capped).
                    foreach (var owned in ownedNftTokens)
                    {
                        var nftToken = Tokens.GetToken(owned.Symbol, PlatformKind.Phantasma);
                        if (nftToken == null)
                        {
                            missingTokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            missingTokens.Add(owned.Symbol);
                            continue;
                        }

                        var nftBalance = await AsyncPhantasma.FromApi<BalanceResult>(
                            (onSuccess, onError) => phantasmaApi.GetTokenBalance(
                                owned.Symbol == null ? keys.Address.Text : keys.Address.Text,
                                owned.Symbol,
                                DomainSettings.RootChainName,
                                onSuccess,
                                onError,
                                timeout: WebClient.DefaultTimeout,
                                retries: NetworkRetryPolicy.Retries),
                            session.Token);

                        var count = ParseTokenAmount(nftBalance?.Amount, 0);
                        if (count <= 0)
                        {
                            // The collection became empty between the page of the index and the
                            // reading of the balance.
                            continue;
                        }

                        balanceMap[owned.Symbol] = new Balance()
                        {
                            Symbol = owned.Symbol,
                            Available = count,
                            Staked = BigInteger.Zero,
                            Claimable = BigInteger.Zero,
                            Chain = nftBalance.Chain,
                            Decimals = nftToken.Decimals,
                            Burnable = nftToken.IsBurnable(),
                            Fungible = false
                        };
                    }

                    var soulDecimals = Tokens.GetTokenDecimals("SOUL", PlatformKind.Phantasma);
                    var kcalDecimals = Tokens.GetTokenDecimals("KCAL", PlatformKind.Phantasma);

                    var stakedAmount = ParseTokenAmount(info.Stake.Amount, soulDecimals);
                    var claimableAmount = ParseTokenAmount(info.Stake.Unclaimed, kcalDecimals);

                    var stakeTimestamp = new Timestamp(info.Stake.Time);

                    if (stakedAmount > 0)
                    {
                        var symbol = "SOUL";
                        if (balanceMap.ContainsKey(symbol))
                        {
                            var entry = balanceMap[symbol];
                            entry.Staked = stakedAmount;
                        }
                        else
                        {
                            var token = Tokens.GetToken(symbol, PlatformKind.Phantasma);
                            var entry = new Balance()
                            {
                                Symbol = symbol,
                                Chain = "main",
                                Staked = stakedAmount,
                                Claimable = BigInteger.Zero,
                                Decimals = token.Decimals,
                                Burnable = token.IsBurnable(),
                                Fungible = token.IsFungible()
                            };
                            balanceMap[symbol] = entry;
                        }
                    }

                    if (claimableAmount > 0)
                    {
                        var symbol = "KCAL";
                        if (balanceMap.ContainsKey(symbol))
                        {
                            var entry = balanceMap[symbol];
                            entry.Claimable = claimableAmount;
                        }
                        else
                        {
                            var token = Tokens.GetToken(symbol, PlatformKind.Phantasma);
                            var entry = new Balance()
                            {
                                Symbol = symbol,
                                Chain = "main",
                                Staked = BigInteger.Zero,
                                Claimable = claimableAmount,
                                Decimals = token.Decimals,
                                Burnable = token.IsBurnable(),
                                Fungible = token.IsFungible()
                            };
                            balanceMap[symbol] = entry;
                        }
                    }

                    balanceMap = balanceMap
                        .OrderBy(b => b.Key != "SOUL")
                        .ThenBy(b => b.Key != "KCAL")
                        .ThenBy(b => b.Key)
                        .ToDictionary(kv => kv.Key, kv => kv.Value);

                    var state = new AccountState()
                    {
                        platform = PlatformKind.Phantasma,
                        address = info.Address,
                        name = info.Name,
                        balances = balanceMap.Values.ToArray(),
                        flags = AccountFlags.None
                    };

                    var soulMasterThreshold = WalletAmountParser.FromDecimal(SoulMasterStakeAmount, soulDecimals);
                    if (stakedAmount >= soulMasterThreshold)
                    {
                        state.flags |= AccountFlags.Master;
                    }

                    state.stakeTime = stakeTimestamp;

                    ReportWalletBalance(PlatformKind.Phantasma, state, session);
                    SetBalanceError(PlatformKind.Phantasma, null, session);

                    if (missingTokens != null && missingTokens.Count > 0)
                    {
                        Log.WriteWarning($"RefreshBalances: detected unknown tokens ({string.Join(", ", missingTokens)}) - reloading token list.");
                        ScheduleBalanceRefreshAfterTokens();
                        TokensReinit();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (PhantasmaRequestException ex)
                {
                    Log.WriteWarning($"RefreshBalances[PHA] {ex.ErrorType}: {ex.Message}");

                    RotateRpcOnWebError(ex);

                    SetBalanceError(PlatformKind.Phantasma, $"Phantasma request failed: {ex.Message}", session);
                    ReportWalletBalance(PlatformKind.Phantasma, null, session);
                }
                catch (FormatException ex)
                {
                    Log.WriteWarning($"RefreshBalances[PHA] parse error: {ex.Message}");
                    SetBalanceError(PlatformKind.Phantasma, $"Error while parsing balances: {ex.Message}", session);
                    ReportWalletBalance(PlatformKind.Phantasma, null, session);
                }
                catch (Exception ex)
                {
                    Log.WriteWarning($"RefreshBalances[PHA] unexpected error: {ex}");
                    SetBalanceError(PlatformKind.Phantasma, $"Error while fetching balances: {ex.Message}", session);
                    ReportWalletBalance(PlatformKind.Phantasma, null, session);
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        public void RefreshHistory(bool force, PlatformKind platforms = PlatformKind.None)
        {
            async Task ExecuteAsync()
            {
                if (!HasSelection)
                {
                    Log.WriteWarning("RefreshHistory: skipped because no account is selected.");
                    return;
                }

                var currentAccount = CurrentAccount;
                if (currentAccount.passwordProtected && string.IsNullOrEmpty(CurrentPasswordHash))
                {
                    Log.WriteWarning("RefreshHistory: skipped because current account is locked.");
                    return;
                }

                var session = CaptureAccountSession();
                var accountName = string.IsNullOrEmpty(currentAccount.name) ? "(unknown)" : currentAccount.name;
                Log.Write($"[History] RefreshHistory start force={force} currentAccount={accountName} currentPlatform={CurrentPlatform} platformsArg={platforms}");
                List<PlatformKind> platformsList;
                if (platforms == PlatformKind.None)
                    platformsList = CurrentAccount.platforms.Split();
                else
                    platformsList = platforms.Split();

                lock (_refreshStatus)
                {
                    RefreshStatus refreshStatus;
                    var now = DateTime.UtcNow;
                    if (_refreshStatus.ContainsKey(PlatformKind.Phantasma))
                    {
                        refreshStatus = _refreshStatus[PlatformKind.Phantasma];

                        refreshStatus.HistoryRefreshing = true;
                        refreshStatus.LastHistoryRefresh = now;

                        _refreshStatus[PlatformKind.Phantasma] = refreshStatus;
                    }
                    else
                    {
                        _refreshStatus.Add(PlatformKind.Phantasma,
                            new RefreshStatus
                            {
                                BalanceRefreshing = false,
                                LastBalanceRefresh = DateTime.MinValue,
                                BalanceRefreshCallback = null,
                                HistoryRefreshing = true,
                                LastHistoryRefresh = now
                            });
                    }
                }

                foreach (var platform in platformsList)
                {
                    HistoryRefreshStarted?.Invoke(platform);
                }

                var wif = this.CurrentWif;
                accountHistoryNotLoaded = false; // First refresh attempt for this wallet has been triggered.

                var keys = PhantasmaKeys.FromWIF(wif);
                try
                {
                    var result = await AsyncPhantasma.FromApi<AccountTransactionsResult, uint, uint>(
                        (onSuccess, onError) => phantasmaApi.GetAddressTransactions(
                            keys.Address.Text,
                            1,
                            20,
                            onSuccess,
                            onError,
                            timeout: WebClient.DefaultTimeout,
                            retries: NetworkRetryPolicy.Retries),
                        session.Token);
                    var (transactions, _, _) = result;

                    if (!IsSessionCurrent(session))
                    {
                        return;
                    }

                    var history = new List<HistoryEntry>();

                    foreach (var tx in transactions.Txs)
                    {
                        history.Add(new HistoryEntry()
                        {
                            hash = tx.Hash,
                            date = new DateTime(1970, 1, 1, 0, 0, 0, 0, System.DateTimeKind.Utc).AddSeconds(tx.Timestamp).ToLocalTime(),
                            url = GetPhantasmaTransactionURL(tx.Hash)
                        });
                    }

                    var platformsLabel = string.Join(",", platformsList);
                    Log.Write($"[History] RefreshHistory success txCount={history.Count} platforms={platformsLabel}");
                    ReportWalletHistory(PlatformKind.Phantasma, history, session);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (PhantasmaRequestException ex)
                {
                    RotateRpcOnWebError(ex);
                    Log.WriteWarning($"[History] RefreshHistory failed (SDK) {ex.ErrorType}: {ex.Message}");
                    ReportWalletHistory(PlatformKind.Phantasma, null, session);
                }
                catch (Exception ex)
                {
                    // Ensure UI does not stay stuck in a perpetual refresh state on unexpected failures.
                    Log.WriteWarning($"RefreshHistory[PHA] unexpected error: {ex}");
                    ReportWalletHistory(PlatformKind.Phantasma, null, session);
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        /// <summary>
        /// Reads every page of a cursor-paginated account endpoint into a single list.
        /// </summary>
        /// <remarks>
        /// The node says that a page is the last one by returning no cursor. It can also return an
        /// empty page together with a cursor, and that is correct behaviour. The loader of the token
        /// balances removes staked and non-fungible rows from a raw range of storage, and it can
        /// drop a whole batch that way.
        /// The loop therefore follows the cursor and never the number of items a page produced.
        /// </remarks>
        /// <param name="what">Names the stream in the log lines emitted when a fetch is cut short.</param>
        /// <param name="fetchPage">Requests one page for the given cursor ("" for the first page).</param>
        private static async Task<List<T>> FetchAllPagesAsync<T>(string what, Func<string, Task<CursorPaginatedResult<T[]>>> fetchPage)
        {
            var items = new List<T>();
            var cursor = string.Empty;

            for (var page = 0; page < AccountMaxPages; page++)
            {
                var result = await fetchPage(cursor);
                if (result?.Result != null)
                {
                    items.AddRange(result.Result);
                }

                var nextCursor = result?.Cursor;
                if (string.IsNullOrEmpty(nextCursor))
                {
                    return items;
                }

                // A cursor that comes back the same means the endpoint is not moving forward.
                // Reading on would never end.
                if (string.Equals(nextCursor, cursor, StringComparison.Ordinal))
                {
                    Log.WriteWarning($"[Balances] {what}: endpoint returned a repeating cursor, stopped with {items.Count} items - the list may be incomplete.");
                    return items;
                }

                cursor = nextCursor;
            }

            Log.WriteWarning($"[Balances] {what}: stopped at the {AccountMaxPages}-page limit with {items.Count} items - the list may be incomplete.");
            return items;
        }

        private Task<List<BalanceResult>> FetchFungibleBalancesAsync(string address, CancellationToken cancellationToken)
        {
            return FetchAllPagesAsync<BalanceResult>(
                "fungible balances",
                cursor => AsyncPhantasma.FromApi<CursorPaginatedResult<BalanceResult[]>>(
                    (onSuccess, onError) => phantasmaApi.GetAccountFungibleTokens(
                        address,
                        string.Empty,
                        0,
                        AccountPageSize,
                        cursor,
                        true,
                        onSuccess,
                        onError,
                        timeout: WebClient.DefaultTimeout,
                        retries: NetworkRetryPolicy.Retries),
                    cancellationToken));
        }

        /// <summary>
        /// Returns the NFT collections in which this address owns at least one item. It reads the
        /// index the chain keeps for owners, which is a few cheap pages however many items each
        /// collection holds.
        /// </summary>
        private Task<List<TokenResult>> FetchOwnedNftTokensAsync(string address, CancellationToken cancellationToken)
        {
            return FetchAllPagesAsync<TokenResult>(
                "owned NFT tokens",
                cursor => AsyncPhantasma.FromApi<CursorPaginatedResult<TokenResult[]>>(
                    (onSuccess, onError) => phantasmaApi.GetAccountOwnedTokens(
                        address,
                        string.Empty,
                        0,
                        AccountPageSize,
                        cursor,
                        true,
                        onSuccess,
                        onError,
                        timeout: WebClient.DefaultTimeout,
                        retries: NetworkRetryPolicy.Retries),
                    cancellationToken));
        }
    }
}
