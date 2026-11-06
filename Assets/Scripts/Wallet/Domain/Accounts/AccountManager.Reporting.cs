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
        /// <param name="partial">
        /// True for a report made while the refresh is still running. The state is published and
        /// BalancesUpdated is raised, so the screen can show what is already known. The refreshing
        /// flag stays set, and the completion callback is NOT used up. Both of those say that the
        /// refresh is over, and they belong to the final report alone.
        /// The progressive balance paint uses this. It shows the token balances before the NFT
        /// counts have arrived.
        /// </param>
        private void ReportWalletBalance(PlatformKind platform, AccountState state, AccountSession session, bool partial = false)
        {
            try
            {
                if (!IsSessionCurrent(session, platform, state?.address))
                {
                    return;
                }

                RefreshStatus refreshStatus;
                lock (_refreshStatus)
                {
                    refreshStatus = _refreshStatus.ContainsKey(platform)
                        ? _refreshStatus[platform]
                        : new RefreshStatus();
                    if (!partial)
                    {
                        refreshStatus.BalanceRefreshing = false;
                    }

                    _refreshStatus[platform] = refreshStatus;
                }

                Log.Write($"[Balances] ReportWalletBalance platform={platform} partial={partial} stateNull={state == null}"); //TODO Check if still needed once refactoring is over

                if (state != null)
                {
                    Log.Write("Received new state for " + platform);

                    var isFirstState = !_states.TryGetValue(platform, out var previousState);
                    if (previousState?.dappTokens != null)
                    {
                        foreach (var entry in previousState.dappTokens)
                        {
                            if (!state.dappTokens.ContainsKey(entry.Key))
                            {
                                state.dappTokens[entry.Key] = entry.Value;
                            }
                        }
                    }

                    _states[platform] = state;

                    // For Link v5 the account is selected from the moment its state exists, because
                    // the dispatcher reads the selected address from the state. Later refreshes
                    // replace the state and are no new selection.
                    if (isFirstState && platform == PlatformKind.Phantasma)
                    {
                        LinkConnectorHost.Instance?.OnAccountSelected();
                    }
                }

                if (!partial)
                {
                    var temp = refreshStatus.BalanceRefreshCallback;
                    lock (_refreshStatus)
                    {
                        refreshStatus.BalanceRefreshCallback = null;
                        _refreshStatus[platform] = refreshStatus;
                    }
                    temp?.Invoke();
                }

                Log.Write($"[Balances] Invoking BalancesUpdated for {platform} (subscribers: {BalancesUpdated?.GetInvocationList()?.Length ?? 0})"); //TODO Check if still needed once refactoring is over
                BalancesUpdated?.Invoke(platform);
            }
            catch (Exception e)
            {
                // Protects against the case where the user leaves the account before the balances
                // arrive. A subscriber that throws still has to be visible in the log, and not
                // disappear.
                Log.WriteWarning($"[Balances] ReportWalletBalance suppressed: {e.Message}");
            }
        }

        // log=false is used for progressive updates to avoid flooding the log.
        private void ReportWalletNft(PlatformKind platform, string symbol, AccountSession session, bool log = true)
        {
            if (!IsSessionCurrent(session))
            {
                return;
            }

            var normalizedSymbol = NormalizeNftSymbol(symbol);
            var key = (platform, normalizedSymbol);
            int? nftCount = null;
            if (!string.IsNullOrEmpty(normalizedSymbol))
            {
                lock (_nftCacheLock)
                {
                    if (_nfts.TryGetValue(key, out var nfts) && nfts != null)
                    {
                        nftCount = nfts.Count;
                    }
                }
            }

            if (nftCount.HasValue)
            {
                if (log)
                {
                    Log.Write($"Received {nftCount.Value} new {symbol} NFTs for {platform}");
                }

                if (CurrentPlatform == PlatformKind.None)
                {
                    CurrentPlatform = platform;
                }

                if (log)
                {
                    Log.Write($"[NFT] Invoking NftsUpdated for {platform} {symbol} (subscribers: {NftsUpdated?.GetInvocationList()?.Length ?? 0})"); //TODO Check if still needed once refactoring is over
                }
                NftsUpdated?.Invoke(platform, symbol);
            }
        }

        private void ReportWalletHistory(PlatformKind platform, List<HistoryEntry> history, AccountSession session)
        {
            try
            {
                if (!IsSessionCurrent(session))
                {
                    return;
                }

                lock (_refreshStatus)
                {
                    if (!_refreshStatus.TryGetValue(platform, out var refreshStatus))
                    {
                        refreshStatus = new RefreshStatus();
                        Log.Write($"[History] ReportWalletHistory: created missing RefreshStatus for {platform}");
                    }
                    refreshStatus.HistoryRefreshing = false;
                    _refreshStatus[platform] = refreshStatus;
                }

                Log.Write($"[History] ReportWalletHistory platform={platform} historyNull={history == null}"); //TODO Check if still needed once refactoring is over

                if (history != null)
                {
                    Log.Write("Received new history for " + platform);
                    _history[platform] = history.ToArray();

                    if (CurrentPlatform == PlatformKind.None)
                    {
                        CurrentPlatform = platform;
                    }
                }

                Log.Write($"[History] Invoking HistoryUpdated for {platform} (subscribers: {HistoryUpdated?.GetInvocationList()?.Length ?? 0})"); //TODO Check if still needed once refactoring is over
                HistoryUpdated?.Invoke(platform);
            }
            catch (Exception e)
            {
                // Protects against the case where the user leaves the account before the history
                // arrives. A subscriber that throws still has to be visible in the log, and not
                // disappear.
                Log.WriteWarning($"[History] ReportWalletHistory suppressed: {e.Message}");
            }
        }


    }
}
