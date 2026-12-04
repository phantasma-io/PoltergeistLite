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

        // The number of balance reads that may run at the same time during a refresh, one per NFT
        // collection. The reason is the same as for the page bound above. The user chooses the
        // endpoint, so the number of parallel requests is capped here. Otherwise it would follow
        // the size of the account.
        private const int BalanceFetchConcurrency = 8;

        // This is for Phantasma alone, on purpose. The other values of PlatformKind exist as
        // addresses derived from the same key. No balance can be read for them, and the old loop
        // over the platforms here was never used.
        public void RefreshBalances(bool force, Action callback = null)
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
                    ScheduleBalanceRefreshAfterTokens(force, callback);
                    if (!tokensReinitInProgress)
                    {
                        TokensReinit();
                    }

                    Log.Write("[Balances] Refresh skipped: tokens not ready, will retry after token reload.");
                    return;
                }

                var session = CaptureAccountSession();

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

                Log.Write($"[Balances] RefreshBalances start force={force} currentPlatform={CurrentPlatform}"); //TODO Check if still needed once refactoring is over
                BalancesRefreshStarted?.Invoke(PlatformKind.Phantasma);

                var wif = CurrentWif;
                var keys = PhantasmaKeys.FromWIF(wif);
                UpdateOpenAccount();
                try
                {
                    // Balances come from two separate lists, and each one is read page by page.
                    // The first list carries the token balances with their amounts. The second
                    // lists the NFT collections in which this address owns at least one item.
                    // Both are read to their last page before anything is reported. A failure half
                    // way through then shows up as an error. Otherwise the user would see a short
                    // balance list and read it as "these tokens are gone".
                    // The ids of the single NFTs are deliberately not listed here. A collection can
                    // hold millions of them. The NFT tab asks for them page by page when it needs
                    // them.
                    //
                    // The account record and the two lists are three separate reads of one address,
                    // so they are sent together instead of one after another. Every HTTP call in
                    // this wallet is a coroutine, and a coroutine can only finish on a tick of the
                    // player loop. A chain of requests therefore costs one frame per request on top
                    // of its network time. With a low UI framerate that cost was larger than the
                    // network time itself.
                    // The session check now happens after the three reads join. A refresh for an
                    // account the user has already left therefore wastes two reads that it used to
                    // skip. In exchange, no refresh pays a network round trip for that check, and
                    // almost every refresh is for the account the user is still on. Both lists
                    // carry session.Token, so they stop with the session in any case.
                    var accountInfoTask = AsyncPhantasma.FromApi<AccountInfoResult>(
                        (onSuccess, onError) => phantasmaApi.GetAccountInfo(
                            keys.Address.Text,
                            onSuccess,
                            onError,
                            timeout: WebClient.DefaultTimeout,
                            retries: NetworkRetryPolicy.Retries),
                        session.Token);
                    var fungibleBalancesTask = FetchFungibleBalancesAsync(keys.Address.Text, session.Token);
                    var ownedNftTokensTask = FetchOwnedNftTokensAsync(keys.Address.Text, session.Token);

                    await Task.WhenAll(accountInfoTask, fungibleBalancesTask, ownedNftTokensTask);

                    var info = await accountInfoTask;
                    var fungibleBalances = await fungibleBalancesTask;
                    var ownedNftTokens = await ownedNftTokensTask;

                    if (!IsSessionCurrent(session, PlatformKind.Phantasma, info?.Address))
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

                    // Each owned NFT collection becomes one row on the balances screen. How many
                    // items it holds comes from the balance of that token. That number is right
                    // however large the collection is. The old getAccount record was not, because
                    // it capped the list of ids it returned.
                    // The list of owned collections carries the data of each token, but not how
                    // many items this address owns. One read per collection is therefore
                    // unavoidable. What is avoidable is sending them one at a time, which made the
                    // refresh grow by one round trip and one frame for every collection.
                    // So: find the known tokens first, then read all the counts in one capped
                    // wave, then build the rows in the order of the list.
                    var knownNftTokens = new List<(TokenResult Owned, TokenResult Token)>();
                    foreach (var owned in ownedNftTokens)
                    {
                        var nftToken = Tokens.GetToken(owned.Symbol, PlatformKind.Phantasma);
                        if (nftToken == null)
                        {
                            missingTokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            missingTokens.Add(owned.Symbol);
                            continue;
                        }

                        knownNftTokens.Add((owned, nftToken));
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

                    // Builds the account state the screen is given. Both the early paint and the
                    // final one call it, so the only difference between them is which rows
                    // balanceMap holds at that moment. The order of the rows and the flags are the
                    // same in both.
                    // The rows are ordered into a local array, and balanceMap itself is left
                    // alone, because the second wave of requests below still adds rows to it.
                    AccountState BuildAccountState()
                    {
                        var ordered = balanceMap
                            .OrderBy(b => b.Key != "SOUL")
                            .ThenBy(b => b.Key != "KCAL")
                            .ThenBy(b => b.Key)
                            .Select(kv => kv.Value)
                            .ToArray();

                        var built = new AccountState()
                        {
                            platform = PlatformKind.Phantasma,
                            address = info.Address,
                            name = info.Name,
                            balances = ordered,
                            flags = AccountFlags.None
                        };

                        var soulMasterThreshold = WalletAmountParser.FromDecimal(SoulMasterStakeAmount, soulDecimals);
                        if (stakedAmount >= soulMasterThreshold)
                        {
                            built.flags |= AccountFlags.Master;
                        }

                        built.stakeTime = stakeTimestamp;
                        return built;
                    }

                    // Shows what is known so far. Everything above came from the first wave of
                    // requests, so the token balances and the staking figures are already final.
                    // Only the NFT count of each collection is still missing. Publishing here puts
                    // SOUL and KCAL on screen one wave earlier. The alternative is to hold the
                    // whole answer back until the slowest collection replies.
                    // The report is marked partial. The refresh therefore stays in progress, and
                    // the completion callback is not used up. Someone may be waiting for the
                    // refresh to end, as the transaction result dialog does, and that caller has
                    // to see it end exactly once.
                    // This is skipped when there is no second wave, because the event would then
                    // be a duplicate of the final one.
                    if (knownNftTokens.Count > 0)
                    {
                        ReportWalletBalance(PlatformKind.Phantasma, BuildAccountState(), session, partial: true);
                    }

                    var nftBalances = await FetchConcurrentlyAsync(
                        knownNftTokens,
                        entry => AsyncPhantasma.FromApi<BalanceResult>(
                            (onSuccess, onError) => phantasmaApi.GetTokenBalance(
                                keys.Address.Text,
                                entry.Owned.Symbol,
                                DomainSettings.RootChainName,
                                onSuccess,
                                onError,
                                timeout: WebClient.DefaultTimeout,
                                retries: NetworkRetryPolicy.Retries),
                            session.Token));

                    if (!IsSessionCurrent(session, PlatformKind.Phantasma, info?.Address))
                    {
                        return;
                    }

                    for (var i = 0; i < knownNftTokens.Count; i++)
                    {
                        var owned = knownNftTokens[i].Owned;
                        var nftToken = knownNftTokens[i].Token;
                        var nftBalance = nftBalances[i];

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

                    ReportWalletBalance(PlatformKind.Phantasma, BuildAccountState(), session);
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

        // This is for Phantasma alone, on purpose, like RefreshBalances above.
        public void RefreshHistory(bool force)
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
                Log.Write($"[History] RefreshHistory start force={force} currentAccount={accountName} currentPlatform={CurrentPlatform}");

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

                HistoryRefreshStarted?.Invoke(PlatformKind.Phantasma);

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

                    Log.Write($"[History] RefreshHistory success txCount={history.Count}");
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

        /// <summary>
        /// Runs <paramref name="fetch"/> for every item and keeps a limited number of requests
        /// running at the same time. Returns the results in the order of the input.
        /// </summary>
        /// <remarks>
        /// The number is limited on purpose. The user chooses the RPC URL, and it may point at a
        /// small private node. A wallet that holds dozens of NFT collections must not open one
        /// connection per collection at once.
        /// Each worker takes the next index to process. The list is not split into fixed batches,
        /// so one slow answer cannot hold up the items behind it.
        /// A request that fails still fails the whole refresh, as it did when these ran one after
        /// another. Task.WhenAll reports it once the running requests have finished.
        /// </remarks>
        private static async Task<TResult[]> FetchConcurrentlyAsync<TSource, TResult>(
            IReadOnlyList<TSource> items,
            Func<TSource, Task<TResult>> fetch)
        {
            var results = new TResult[items.Count];
            if (items.Count == 0)
            {
                return results;
            }

            var nextIndex = -1;

            async Task RunWorkerAsync()
            {
                while (true)
                {
                    var index = Interlocked.Increment(ref nextIndex);
                    if (index >= items.Count)
                    {
                        return;
                    }

                    results[index] = await fetch(items[index]);
                }
            }

            var workers = new Task[Math.Min(BalanceFetchConcurrency, items.Count)];
            for (var i = 0; i < workers.Length; i++)
            {
                workers[i] = RunWorkerAsync();
            }

            await Task.WhenAll(workers);
            return results;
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
