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
        // TokenPriceCache holds the prices in money and the currency now shown. These members pass
        // the calls on to it, so the pricing API of AccountManager stays as it was.
        private TokenPriceCache _priceCache;

        public string CurrentTokenCurrency => _priceCache.CurrentTokenCurrency;
        public IEnumerable<string> Currencies => _priceCache.Currencies;

        public string GetTokenWorth(string symbol, BigInteger amount, uint decimals)
            => _priceCache.GetTokenWorth(symbol, amount, decimals);

        public void RefreshTokenPrices() => _priceCache.Refresh();

        // The reason the last token load failed. The screen can then name the real problem instead
        // of saying that the endpoint cannot be reached. It is kept until a load succeeds.
        public TokensInitFailureKind TokensInitFailure { get; private set; } = TokensInitFailureKind.None;

        private async Task<TokenResult[]> GetTokensAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                try
                {
                    // This breaks the rule about not calling deprecated RPC, on purpose. The node
                    // marks the extended flag as deprecated. On the current node it is still the
                    // only thing that fills TokenResult.Metadata, and TokenIconCache takes every
                    // token icon out of that field. Dropping the flag would remove all token icons
                    // without any error.
                    // Remove it once the RPC serves the token metadata without it.
                    var tokens = await AsyncPhantasma.FromApi<TokenResult[]>(
                        (onSuccess, onError) => phantasmaApi.GetTokens(true, onSuccess, onError, 10, NetworkRetryPolicy.Retries),
                        cancellationToken);
                    TokensInitFailure = TokensInitFailureKind.None;
                    return tokens;
                }
                catch (PhantasmaRequestException ex)
                {
                    if (rpcAvailablePhantasma > 0 && Settings.nexusKind == NexusKind.Main_Net && ex.ErrorType == EPHANTASMA_SDK_ERROR_TYPE.WEB_REQUEST_ERROR)
                    {
                        ChangeFaultyRPCURL(PlatformKind.Phantasma);
                        continue;
                    }

                    _priceCache.ResetCurrency();
                    Settings.settingRequireReconfiguration = true;
                    // Only a failure of the connection itself means the address is worth looking at
                    // again. An answer the wallet cannot read arrives over a working connection.
                    // The node may be newer than this build, or a proxy may sit in between. Such an
                    // answer must not be reported as a connection that failed.
                    TokensInitFailure = ex.ErrorType == EPHANTASMA_SDK_ERROR_TYPE.WEB_REQUEST_ERROR
                        ? TokensInitFailureKind.EndpointUnreachable
                        : TokensInitFailureKind.UnreadableResponse;
                    Status = "ok"; // We are launching with uninitialized tokens,
                                   // to allow user to edit settings.

                    Log.WriteWarning("Error: Launching with uninitialized tokens.");
                    Log.WriteWarning("Tokens initialization error: " + ex.Message);
                    return Array.Empty<TokenResult>();
                }
            }
        }

        // Fetches one token by its Carbon id and adds it to the token list in memory.
        // It is used when a Carbon description names a token that was created after the wallet last
        // loaded the full list. A new currency on the marketplace is the usual case. One new token
        // then does not block the WalletLink signing prompt.
        // Returns true once the token is there. False leaves the original mapping error to be
        // shown.
        public async Task<bool> TryLoadMissingTokenByCarbonIdAsync(ulong carbonId, CancellationToken cancellationToken)
        {
            // Something else may have loaded it already, for example a token reload running at the
            // same time.
            lock (Tokens.__lockObj)
            {
                if (Tokens.TryGetTokenByCarbonId(carbonId, out _))
                {
                    return true;
                }
            }

            if (phantasmaApi == null)
            {
                return false;
            }

            TokenResult token;
            try
            {
                // An empty symbol selects the token by its Carbon id (see PhantasmaAPI.GetToken).
                token = await AsyncPhantasma.FromApi<TokenResult>(
                    (onSuccess, onError) => phantasmaApi.GetToken("", true, carbonId, onSuccess, onError, WebClient.DefaultTimeout, NetworkRetryPolicy.Retries),
                    cancellationToken);
            }
            catch (PhantasmaRequestException ex)
            {
                Log.WriteWarning($"Lazy token fetch by carbon id {carbonId} failed: {ex.Message}");
                return false;
            }

            // Protects against a node that returns a different token than the one asked for.
            if (token == null || string.IsNullOrWhiteSpace(token.CarbonId) ||
                !ulong.TryParse(token.CarbonId, out var parsed) || parsed != carbonId)
            {
                return false;
            }

            lock (Tokens.__lockObj)
            {
                // Checked again after the await, in case the token was added in the meantime. This
                // keeps it out of the list twice.
                if (Tokens.TryGetTokenByCarbonId(carbonId, out _))
                {
                    return true;
                }

                Tokens.AddToken(token);
            }

            return true;
        }

        private void TokensReinit()
        {
            if (tokensReinitInProgress)
                return;

            TokensReinitRoutineAsync(CancellationToken.None).Forget(LogTaskException);
        }

        private async Task TokensReinitRoutineAsync(CancellationToken cancellationToken)
        {
            tokensReinitInProgress = true;
            try
            {
                var tokens = await GetTokensAsync(cancellationToken);
                if (tokens.Length > 0)
                {
                    lock (Tokens.__lockObj)
                    {
                        Tokens.Init(tokens);
                    }

                    if (TextureProvider.Instance != null)
                    {
                        TextureProvider.Instance.UnloadTokens();
                    }

                }

                _priceCache.ResetCurrency();

                Status = "ok";
            }
            finally
            {
                // Cleared in finally. An unexpected exception out of the fetch or the init used to
                // leave this flag set. Every balance refresh then stopped and waited for a token
                // reload that would not run again before a restart.
                tokensReinitInProgress = false;
            }

            // The token data is ready again, so the prices are refreshed and the amounts in money
            // can be shown right away.
            RefreshTokenPrices();

            if (refreshBalancesAfterTokenReload)
            {
                var refreshForce = refreshBalancesAfterTokenReloadForce;
                var refreshPlatforms = refreshBalancesAfterTokenReloadPlatforms;
                var refreshCallback = refreshBalancesAfterTokenReloadCallback;
                refreshBalancesAfterTokenReload = false;
                refreshBalancesAfterTokenReloadForce = false;
                refreshBalancesAfterTokenReloadPlatforms = PlatformKind.None;
                refreshBalancesAfterTokenReloadCallback = null;

                if (HasSelection)
                {
                    RefreshBalances(refreshForce, refreshPlatforms, refreshCallback);
                }
            }
        }

        public void RequestTokensReload()
        {
            ScheduleBalanceRefreshAfterTokens();
            TokensReinit();
        }

        private void ScheduleBalanceRefreshAfterTokens(bool force = true, PlatformKind platforms = PlatformKind.None, Action callback = null)
        {
            refreshBalancesAfterTokenReload = true;
            refreshBalancesAfterTokenReloadForce = force || refreshBalancesAfterTokenReloadForce;
            // If caller specifies a platform set, keep the most recent explicit one; otherwise leave previous value.
            if (platforms != PlatformKind.None)
            {
                refreshBalancesAfterTokenReloadPlatforms = platforms;
            }

            if (callback != null)
            {
                refreshBalancesAfterTokenReloadCallback += callback;
            }
        }


        public void UpdateAPIs(bool possibleNexusChange = false)
        {
            // Every call goes to the structured route. The node serves the same set of methods on
            // both routes, so there is nothing to split between two clients. See ToStructuredRpcUrl.
            var rpcUrl = Settings.phantasmaRPCURL.ToStructuredRpcUrl();
            Log.Write("reinit APIs => " + rpcUrl);
            phantasmaApi = new PhantasmaAPI(rpcUrl);

            // Gas prices differ from one nexus to another, and the endpoint has just changed. The
            // cached config therefore no longer describes the chain the next transactions are built
            // for.
            GasConfigProvider.Invalidate();

            if (possibleNexusChange)
            {
                // The network changed. Load the token list again, and make sure the balances are
                // read again once the tokens are back.
                ScheduleBalanceRefreshAfterTokens();
                TokensReinit();
            }
        }

        private void LoadNexus()
        {
            UpdateAPIs(true);
        }

        private static BigInteger ParseTokenAmount(string amount, uint decimals)
        {
            if (string.IsNullOrWhiteSpace(amount))
            {
                return BigInteger.Zero;
            }

            if (amount.Contains(".") || amount.Contains(","))
            {
                throw new FormatException($"Unexpected fractional amount '{amount}' for token with {decimals} decimals.");
            }

            if (!BigInteger.TryParse(amount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var raw))
            {
                throw new FormatException($"Cannot parse amount '{amount}'");
            }

            return raw;
        }

    }
}
