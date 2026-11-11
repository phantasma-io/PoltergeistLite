using System;
using System.Threading;
using System.Threading.Tasks;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.Unity.Core;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Prices the Carbon transactions the wallet builds itself. Their ceilings go straight into
    /// <c>TxMsg.maxGas</c> and <c>TxMsg.maxData</c>.
    /// </summary>
    /// <remarks>
    /// The user chooses between this shape and a VM script through Settings.useVmTransactions. The
    /// chain prices the two shapes in different ways, and scripts are priced by
    /// <see cref="WalletScriptFeeEstimator"/>.
    /// The ceilings of a Carbon transaction come from the Tier-1 SDK planner. The planner reads the
    /// operation out of the message and prices it with the chain's own formula.
    /// A Carbon message is priced without a network call, against the cached chain config. An NFT
    /// burn is the one exception. What a burned NFT holds is not in the message, so the node reads
    /// it.
    /// The offer carries no padding. A fact the plan had to assume is priced at the value that
    /// costs more, and the chain returns whatever the settled bill does not use.
    /// The node's dry run, where it is served, sharpens the numbers shown and gives a verdict, see
    /// <see cref="WalletFeeDryRun"/>. It never moves the ceilings of a Carbon transaction.
    /// This class never branches on the gas model version for pricing. It hands the live chain
    /// config to the SDK, and the SDK applies the formula that config selects.
    /// </remarks>
    public sealed class WalletCarbonFeeEstimator
    {
        private readonly WalletFeeDryRun _dryRun;

        // The margin the user set, read on every estimate. It is zero unless someone changed it.
        private readonly Func<int> _offerMarginPercent;

        public WalletCarbonFeeEstimator(WalletFeeDryRun dryRun, Func<int> offerMarginPercent = null)
        {
            _dryRun = dryRun ?? throw new ArgumentNullException(nameof(dryRun));
            _offerMarginPercent = offerMarginPercent;
        }

        // Raises the offer of a transaction the wallet builds itself by the user's margin. A
        // transaction a dapp built keeps the ceilings the dapp chose, so this is never applied to
        // one.
        private WalletFeeEstimate WithOfferMargin(WalletFeeEstimate estimate)
        {
            return estimate.WithOfferMargin(OfferMarginPercent);
        }

        private int OfferMarginPercent => _offerMarginPercent == null ? 0 : _offerMarginPercent();

        /// <summary>
        /// Estimates a native Carbon transaction. The ceilings go straight into
        /// <c>TxMsg.maxGas</c> and <c>TxMsg.maxData</c>.
        /// </summary>
        /// <remarks>
        /// The planner reads the operation, the token id, the instance count and the form of the
        /// recipient out of the message. No caller states them.
        /// A transaction that burns NFTs is the one shape this method cannot price. Such a burn
        /// gives the owner back everything the NFT holds, and the message does not say what that
        /// is. Use <see cref="EstimateNftBurnAsync"/> for it.
        /// </remarks>
        /// <param name="tx">
        /// The transaction as built so far, with its real payload set. Its gas and expiry fields may
        /// still be zero. Those fields take the same number of bytes whatever their value, so
        /// filling them in later cannot change the size the planner measures here.
        /// </param>
        /// <param name="options">
        /// Facts about the chain that the message does not carry. Null leaves every one of them
        /// unstated. An unstated fact is priced at the value that costs more, so the offer still
        /// covers the bill. The estimate then reports itself as an upper bound.
        /// </param>
        public async Task<WalletFeeEstimate> EstimateCarbonAsync(TxMsg tx, FeePlanOptions options = null)
        {
            var (snapshot, plan, estimate) = await PlanAsync(tx, options);
            return await _dryRun.RefineWithTier2Async(estimate, ProbeFor(tx, plan, estimate, snapshot), snapshot);
        }

        /// <summary>
        /// Returns the gas offer of a native Carbon transaction, in kcal-base, without asking the
        /// node.
        /// </summary>
        /// <remarks>
        /// It is the ceiling that <see cref="EstimateCarbonAsync"/> puts into the message, because
        /// the node's dry run never moves the ceilings of a Carbon transaction.
        /// </remarks>
        public async Task<ulong> PlanGasOfferAsync(TxMsg tx)
        {
            var (_, _, estimate) = await PlanAsync(tx, null);
            return estimate.MaxGas;
        }

        // Prices the message with the planner and adds the user's margin.
        private async Task<(WalletGasConfigSnapshot Snapshot, FeePlan Plan, WalletFeeEstimate Estimate)> PlanAsync(TxMsg tx, FeePlanOptions options)
        {
            var snapshot = await _dryRun.RequireGasConfigAsync();
            var plan = FeePlanner.Plan(tx, snapshot.Config, WalletFeeDryRun.PlanOptionsFor(tx, options));
            return (snapshot, plan, WithOfferMargin(WalletFeeEstimate.FromPlan(plan)));
        }

        /// <summary>
        /// Estimates a Carbon transaction that burns NFTs, one instance or a batch of them.
        /// </summary>
        /// <remarks>
        /// Burning an NFT gives the owner back everything it holds. The chain charges one transfer
        /// and one lookup for each returned asset.
        /// The message does not say what an NFT holds, and there is no safe value to assume, so the
        /// plan comes from the node. <c>PlanCarbonTransaction</c> reads what every burned NFT holds
        /// and prices it. Nothing is signed.
        /// </remarks>
        /// <param name="tx">The burn as built so far, with its gas fields still at zero.</param>
        /// <param name="keys">
        /// The keys the send path will sign this message with. A Call_Multi message chooses its own
        /// signatures, and each signature is billed. A plan made for a different set of keys would
        /// therefore price a different transaction.
        /// </param>
        public async Task<WalletFeeEstimate> EstimateNftBurnAsync(TxMsg tx, IKeyPair[] keys)
        {
            if (keys == null || keys.Length == 0)
            {
                throw new ArgumentException("The burn has to be planned for the keys that will sign it.", nameof(keys));
            }

            var snapshot = await _dryRun.RequireGasConfigAsync();
            var plan = await PlanThroughNodeAsync(tx, keys);
            var estimate = WithOfferMargin(WalletFeeEstimate.FromPlan(plan));
            return await _dryRun.RefineWithTier2Async(estimate, ProbeFor(tx, plan, estimate, snapshot), snapshot);
        }

        // Returns the copy of the transaction that the dry-run is run on. It carries the ceilings
        // that will really be offered, which are the planned ones plus the user's margin, and an
        // expiry that has not passed. The caller's own transaction is not changed, so the send path
        // can stamp its own values on it later.
        private static TxMsg ProbeFor(in TxMsg tx, FeePlan plan, WalletFeeEstimate estimate, WalletGasConfigSnapshot snapshot)
        {
            var probe = plan.Apply(tx);
            probe.maxGas = estimate.MaxGas;
            probe.maxData = estimate.MaxData;
            probe.expiry = WalletFeeDryRun.EstimateExpiryMs(snapshot);
            return probe;
        }

        // Asks the node to price the message. The node reads the gas config and what every burned
        // NFT holds. Nothing is signed.
        private Task<FeePlan> PlanThroughNodeAsync(TxMsg tx, IKeyPair[] keys)
        {
            // WalletFeeDryRun allows the API to be left out, because a caller that only needs the
            // offline estimate never reaches this method. Such a caller asking for an NFT burn has
            // to read what it did wrong, not a null reference.
            var api = _dryRun.Api;
            if (api == null)
            {
                throw new InvalidOperationException("Phantasma API is not available yet.");
            }

            return AsyncPhantasma.FromApi<FeePlan>(
                (onSuccess, onError) => api.PlanCarbonTransaction(
                    keys,
                    tx,
                    null,
                    onSuccess,
                    onError,
                    timeout: NetworkRetryPolicy.BlockingRequestTimeoutSeconds,
                    retries: NetworkRetryPolicy.Retries),
                CancellationToken.None);
        }
    }
}
