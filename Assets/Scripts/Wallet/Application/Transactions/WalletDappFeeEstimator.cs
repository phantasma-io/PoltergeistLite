using System;
using System.Threading.Tasks;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.Unity.Core.Logging;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Quotes the transactions a dapp built and sent through Phantasma Link, with the ceilings they
    /// are signed with. The quote is what the prompt that asks the user shows.
    /// </summary>
    public sealed class WalletDappFeeEstimator
    {
        private readonly WalletFeeDryRun _dryRun;

        public WalletDappFeeEstimator(WalletFeeDryRun dryRun)
        {
            _dryRun = dryRun ?? throw new ArgumentNullException(nameof(dryRun));
        }

        /// <summary>
        /// Quotes a Carbon transaction a dapp sent, as the wallet will sign it. This only produces
        /// the numbers shown on the prompt that asks the user to allow it.
        /// </summary>
        /// <remarks>
        /// A message whose operation the planner knows is priced with that operation. Pricing one
        /// as a plain script sets its policy fee to zero, so a call that carries such a fee would
        /// be quoted far below what the chain settles.
        /// A Call, a Trade or a script cannot be priced here at all, because the wallet cannot see
        /// what someone else's code does. Their quote is the ceiling the transaction itself
        /// declares, shown with "up to" in front, until the Tier-2 dry-run sharpens it.
        /// A dapp that leaves the gas offer at zero asks the wallet to price the message. The send
        /// path signs it through the SDK's SignAndSendCarbonTransaction, which plans such a message
        /// with FeePlanner first. The quote applies that same plan, so the prompt and the dry run see
        /// the message that is signed. A dry run of the offer of zero would report a failure for a
        /// message that is never sent. The Link v5 paths refuse such a message before this point.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The gas offer is zero, and the planner
        /// cannot price the message offline, as an NFT burn whose contents only the chain knows.
        /// The SDK reads them from the chain when it signs the message.</exception>
        public async Task<WalletFeeEstimate> EstimateDappCarbonAsync(TxMsg tx)
        {
            var snapshot = await _dryRun.RequireGasConfigAsync();
            var planned = TryPlanOffline(tx, snapshot, out var plan);
            if (tx.maxGas == 0)
            {
                if (!planned)
                {
                    throw new InvalidOperationException("This transaction leaves its fee to the wallet and cannot be priced before it is signed.");
                }

                tx = plan.Apply(tx);
            }

            // The ceilings shown are the ones the chain will enforce: the dapp's own, or the
            // planned ones when the dapp left the offer at zero. The plan sharpens the expected
            // bill, and it shows when the dapp offers less than the chain takes.
            var quote = WalletFeeEstimate.FromDeclaredCeilings(tx.maxGas, tx.maxData);
            if (planned)
            {
                quote = quote.WithExpectedBill(plan.ExpectedGasBill);
                var shortOffer = DescribeShortOffer(tx, plan);
                if (shortOffer != null)
                {
                    quote = quote.WithAbort(shortOffer);
                }
            }

            // Runs the dry-run on the transaction the wallet will sign, with the dapp's own expiry.
            return await _dryRun.RefineWithTier2Async(quote, tx, snapshot);
        }

        /// <summary>
        /// Returns why a dapp's Carbon transaction cannot settle, when its gas offer is below the
        /// bill of an exact plan. Returns null when the offer covers the plan, when the plan is only
        /// a bound, or when the dapp left the gas offer at zero.
        /// </summary>
        /// <remarks>
        /// The chain aborts a transaction whose offer is below its bill, and it bills the work done.
        /// Where the node's dry run answers, its own verdict replaces this one. When the node gives
        /// no answer, or refuses to run a large message, this is the only warning the user gets.
        /// A gas offer of zero is left alone. <see cref="EstimateDappCarbonAsync"/> quotes such a
        /// message with the offer the planner sets, the one the send path signs.
        /// </remarks>
        internal static string DescribeShortOffer(in TxMsg tx, FeePlan plan)
        {
            if (tx.maxGas == 0 || plan == null || !plan.Exact || plan.ExpectedGasBill <= tx.maxGas)
            {
                return null;
            }

            return "The fee this transaction offers is below what the network charges for it.";
        }

        /// <summary>
        /// Prices a message a dapp sent, against the cached chain config. Returns false when the
        /// planner refuses the message. The transaction's own declared ceilings are then the only
        /// numbers the wallet has.
        /// </summary>
        /// <remarks>
        /// The planner refuses two kinds of message. The first is an NFT burn. Pricing it means
        /// reading what every burned NFT holds, and the wallet does not spend those network calls
        /// on a transaction it did not build itself. The second is a transaction type the planner
        /// has no model for.
        /// Neither one is an error. The dapp declared its ceilings, the prompt shows them with
        /// "up to" in front, and the Tier-2 dry-run sharpens them where the node serves one. A
        /// message that leaves its gas offer at zero declared none, and it gets no quote, see
        /// <see cref="EstimateDappCarbonAsync"/>.
        /// </remarks>
        private static bool TryPlanOffline(in TxMsg tx, WalletGasConfigSnapshot snapshot, out FeePlan plan)
        {
            try
            {
                plan = FeePlanner.Plan(tx, snapshot.Config, WalletFeeDryRun.PlanOptionsFor(tx, null));
                return true;
            }
            catch (Exception ex)
            {
                Log.Write($"A dapp transaction could not be priced offline: {ex.Message}");
                plan = null;
                return false;
            }
        }

        /// <summary>
        /// Quotes a VM script a dapp sent. The ceiling is read from the script's own AllowGas call,
        /// and the node refuses outright a script that has no such call. Returns null when the
        /// script cannot be read, because there is then no honest number to show.
        /// </summary>
        /// <param name="gasFromPublicKey">The public key of the account that will sign. It turns on the Tier-2 dry-run.</param>
        public async Task<WalletFeeEstimate> EstimateDappScriptAsync(string nexus, string chain, byte[] script, byte[] payload, byte[] gasFromPublicKey)
        {
            if (script == null)
            {
                throw new ArgumentNullException(nameof(script));
            }

            var payloadBytes = _dryRun.ResolvePayload(payload);
            WalletFeeDryRun.RequirePayloadFits(payloadBytes);

            var snapshot = await _dryRun.RequireGasConfigAsync();
            if (!WalletFeeDryRun.TryReadScriptGasCeiling(script, out var declaredMaxGas))
            {
                return null;
            }

            // A script transaction sets no storage ceiling of its own, because the node converts
            // it with maxData left unlimited. The declared bound therefore covers gas alone.
            var quote = WalletFeeEstimate.FromDeclaredScriptCeiling(declaredMaxGas);
            if (gasFromPublicKey == null)
            {
                return quote;
            }

            var probe = WalletFeeDryRun.BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            probe.maxGas = declaredMaxGas;
            probe.maxData = ulong.MaxValue;
            probe.expiry = WalletFeeDryRun.EstimateExpiryMs(snapshot);
            probe.payload = WalletFeeDryRun.PayloadForWire(payloadBytes);
            return await _dryRun.RefineWithTier2Async(quote, probe, snapshot);
        }
    }
}
