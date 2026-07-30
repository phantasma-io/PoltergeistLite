using System;
using System.Threading;
using System.Threading.Tasks;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.Unity.Core.Logging;
using Poltergeist.Wallet;

namespace Poltergeist
{
    /// <summary>
    /// Raised when the endpoint the wallet is pointed at does not serve a usable gas configuration.
    /// </summary>
    /// <remarks>
    /// It carries a sentence the user can act on, because it reaches the transaction dialogs
    /// directly. The transport error underneath is kept as the inner exception, for the log. It is
    /// not shown to the user.
    /// </remarks>
    public sealed class WalletGasConfigUnavailableException : Exception
    {
        public WalletGasConfigUnavailableException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// The chain fee parameters one estimate works from. They are the config stored on the chain,
    /// together with the values getGasConfig reports next to it.
    /// </summary>
    public sealed class WalletGasConfigSnapshot
    {
        /// <summary>The config in the form the SDK fee estimator reads.</summary>
        public GasConfig Config { get; }

        /// <summary>The fee model of the chain. 1 is the original one, 2 is gas model v2. It is used
        /// only to skip a Tier-2 request that an older chain answers with an error. No fee is ever
        /// computed differently because of it.</summary>
        public uint GasModelVersion { get; }

        /// <summary>The furthest point in the future a transaction expiry may sit. Beyond it the
        /// chain rejects the transaction.</summary>
        public TimeSpan ExpiryWindow { get; }

        /// <summary>The moment this snapshot was fetched. The refresh interval counts from it.</summary>
        public DateTime FetchedAtUtc { get; }

        public WalletGasConfigSnapshot(GasConfig config, uint gasModelVersion, TimeSpan expiryWindow, DateTime fetchedAtUtc)
        {
            Config = config;
            GasModelVersion = gasModelVersion;
            ExpiryWindow = expiryWindow;
            FetchedAtUtc = fetchedAtUtc;
        }
    }

    /// <summary>
    /// Caches the chain's gas configuration, which is the input every fee estimate needs.
    /// </summary>
    /// <remarks>
    /// The gas config on the chain changes only through a governance decision. It is therefore
    /// fetched once per RPC endpoint and refreshed on a timer, not once per transaction.
    /// When a refresh fails, the last good snapshot keeps being served. An old config is still the
    /// config of this chain until governance changes it. Blocking every transaction because one RPC
    /// call failed would cost the user something and gain nothing.
    /// <see cref="AccountManager.UpdateAPIs"/> clears the cache whenever the endpoint or the nexus
    /// changes. Prices differ between nexuses, so a snapshot must never cross that line.
    /// This class also remembers, per endpoint, whether the Tier-2 estimate service answers. A node
    /// that has no query plane is then tried once per interval instead of once per quote.
    /// </remarks>
    public sealed class WalletGasConfigProvider
    {
        // How often a healthy endpoint is refreshed, and the shorter delay used after a refresh
        // failed while an old snapshot is being served.
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan FailedRefreshRetryInterval = TimeSpan.FromMinutes(1);

        // The time the Tier-2 estimate service stays muted after a call to it failed.
        private static readonly TimeSpan EstimateServiceRetryInterval = TimeSpan.FromMinutes(5);

        private readonly Func<PhantasmaAPI> _apiProvider;

        // Hooks for the tests. EditMode tests put a prepared answer and a clock they control here.
        // They can then run the cache and the stale-serve behaviour without a network and without
        // waiting ten real minutes.
        private readonly Func<Task<GasConfigResult>> _fetchOverride;
        private readonly Func<DateTime> _utcNow;

        // The fetch that is running or has finished, the last snapshot that succeeded, and the
        // earliest time a new refresh may start.
        // These fields are only ever touched on the Unity main thread. AsyncPhantasma posts every
        // SDK callback back to that thread, and every caller is an async method that runs on it.
        // No lock is needed here.
        private Task<WalletGasConfigSnapshot> _pending;
        private WalletGasConfigSnapshot _lastGood;
        private DateTime _nextRefreshAtUtc = DateTime.MinValue;
        private DateTime _estimateServiceRetryAtUtc = DateTime.MinValue;

        public WalletGasConfigProvider(Func<PhantasmaAPI> apiProvider,
            Func<Task<GasConfigResult>> fetchOverride = null,
            Func<DateTime> utcNow = null)
        {
            if (apiProvider == null && fetchOverride == null)
            {
                throw new ArgumentNullException(nameof(apiProvider));
            }

            _apiProvider = apiProvider;
            _fetchOverride = fetchOverride;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Drops everything cached, so the next estimate reads the current endpoint again. It is
        /// called on every change of endpoint or nexus. The stale-serve fallback must not survive
        /// such a change. A snapshot from another chain is wrong, and being recent would not help.
        /// </summary>
        public void Invalidate()
        {
            _pending = null;
            _lastGood = null;
            _nextRefreshAtUtc = DateTime.MinValue;
            _estimateServiceRetryAtUtc = DateTime.MinValue;
        }

        /// <summary>
        /// True when a Tier-2 estimateTransaction call is worth attempting on this endpoint.
        /// </summary>
        public bool ShouldTryEstimateService => _utcNow() >= _estimateServiceRetryAtUtc;

        /// <summary>
        /// Mutes Tier-2 attempts for a while after one failed. Some nodes do not have the service at
        /// all, because they have no query plane or run an older chain. Trying again on every quote
        /// would add one useless request to every transaction the user prices.
        /// </summary>
        public void ReportEstimateServiceFailure()
        {
            _estimateServiceRetryAtUtc = _utcNow() + EstimateServiceRetryInterval;
        }

        /// <summary>
        /// Returns the current chain fee parameters, fetching them once and sharing the result.
        /// </summary>
        /// <remarks>
        /// Callers that arrive at the same time share one request. Several drafts can be priced
        /// within one frame, and the config is the same for all of them.
        /// A fetch that failed is not kept, so the next call tries again instead of spoiling every
        /// later estimate.
        /// This method takes no CancellationToken on purpose. The task is shared, so one caller who
        /// walks away must not cancel the fetch the others are waiting for. What ends the wait is
        /// the request timeout set in <see cref="FetchAsync"/>. Without that timeout, an endpoint
        /// that never answers would leave this shared task waiting for the rest of the session, and
        /// every later estimate would wait with it.
        /// </remarks>
        public Task<WalletGasConfigSnapshot> GetAsync()
        {
            var pending = _pending;
            if (pending != null && !pending.IsFaulted && !pending.IsCanceled)
            {
                // Hand out the shared task while the fetch is still running, or while the snapshot
                // is recent enough. After _nextRefreshAtUtc the code below starts a new refresh.
                if (!pending.IsCompleted || _utcNow() < _nextRefreshAtUtc)
                {
                    return pending;
                }
            }

            pending = RefreshAsync();
            _pending = pending;
            return pending;
        }

        private async Task<WalletGasConfigSnapshot> RefreshAsync()
        {
            try
            {
                var snapshot = await FetchAsync();
                _lastGood = snapshot;
                _nextRefreshAtUtc = _utcNow() + RefreshInterval;
                return snapshot;
            }
            catch (Exception ex) when (_lastGood != null)
            {
                // The last good snapshot still describes this chain, so it is served again. The
                // next attempt comes sooner than usual, so the config catches up as soon as the
                // endpoint works again.
                Log.WriteWarning($"getGasConfig refresh failed, keeping the cached config from {_lastGood.FetchedAtUtc:u}: {ex.Message}");
                _nextRefreshAtUtc = _utcNow() + FailedRefreshRetryInterval;
                return _lastGood;
            }
        }

        private async Task<WalletGasConfigSnapshot> FetchAsync()
        {
            GasConfigResult result;
            if (_fetchOverride != null)
            {
                result = await _fetchOverride();
            }
            else
            {
                var api = _apiProvider();
                if (api == null)
                {
                    throw new InvalidOperationException("Phantasma API is not available yet.");
                }

                try
                {
                    // This is not retried. A node either publishes getGasConfig or it does not, so
                    // the same failure repeats for this endpoint. Retrying would only make the user
                    // wait longer before the error appears.
                    result = await AsyncPhantasma.FromApi<GasConfigResult>(
                        (onSuccess, onError) => api.GetGasConfig(
                            onSuccess,
                            onError,
                            timeout: NetworkRetryPolicy.BlockingRequestTimeoutSeconds,
                            retries: 0),
                        CancellationToken.None);
                }
                catch (PhantasmaRequestException ex)
                {
                    // The error the SDK reports is a long HTTP dump over several lines. Every fee
                    // estimate in the wallet passes through here, so that dump would end up in a
                    // dialog the user reads, and it would not name a cause. The dump stays in the
                    // log, and the user gets the sentence below.
                    Log.WriteWarning($"getGasConfig failed: {ex.ErrorType}: {ex.Message}");
                    throw new WalletGasConfigUnavailableException(
                        "This network does not publish a gas configuration, so transactions cannot be priced against it.",
                        ex);
                }
            }

            // ToGasConfig throws when the node says it runs gas model v2 and then leaves out one of
            // the v2 fields. It is better to fail the estimate here. Pricing a transaction from
            // fields that were quietly set to zero would produce an offer the chain rejects.
            return new WalletGasConfigSnapshot(
                result.ToGasConfig(),
                result.GasModelVersion,
                TimeSpan.FromMilliseconds(result.ExpiryWindow),
                _utcNow());
        }
    }
}
