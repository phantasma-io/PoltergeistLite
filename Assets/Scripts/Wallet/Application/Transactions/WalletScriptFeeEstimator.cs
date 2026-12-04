using System;
using System.Numerics;
using System.Threading.Tasks;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.Unity.Core.Logging;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds and prices the VM scripts the wallet sends itself, such as a stake, a claim, or a
    /// transfer when "Use VM transactions" is on.
    /// </summary>
    /// <remarks>
    /// A script declares nothing directly: the node parses the script's
    /// <c>gas.AllowGas(from, to, price, limit)</c> call and derives <c>maxGas = price * limit</c>
    /// from it, so the estimate has to be known before the script is built.
    /// No formula prices the work of a script, so its ceiling comes from the node, which dry-runs a
    /// copy of the script first. See <see cref="BuildScriptWithGasAsync"/>.
    /// This class never branches on the gas model version for pricing. It hands the live chain
    /// config to the SDK, and the SDK applies the formula that config selects.
    /// </remarks>
    public sealed class WalletScriptFeeEstimator
    {
        private readonly WalletFeeDryRun _dryRun;

        // The gas values used to measure a script in BuildScriptWithGasAsync. The limit is the
        // largest number the chain accepts, because it rejects a price times limit above INT64_MAX.
        // No real ceiling therefore takes more bytes than this one.
        private static readonly BigInteger ProbeGasPrice = BigInteger.One;
        private static readonly BigInteger ProbeGasLimit = long.MaxValue;

        // The margin the user set, read on every estimate. It is zero unless someone changed it.
        private readonly Func<int> _offerMarginPercent;

        // The liquid KCAL of the account that pays, in kcal-base, read when a script is priced. It
        // bounds the offer the node is asked to dry-run a script with, see
        // AskNodeForScriptCeilingAsync. Null leaves every script on its Tier-1 ceiling.
        private readonly Func<BigInteger> _availableFuel;

        public WalletScriptFeeEstimator(WalletFeeDryRun dryRun, Func<int> offerMarginPercent = null,
            Func<BigInteger> availableFuel = null)
        {
            _dryRun = dryRun ?? throw new ArgumentNullException(nameof(dryRun));
            _offerMarginPercent = offerMarginPercent;
            _availableFuel = availableFuel;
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
        /// Estimates a Phantasma VM script transaction from the exact script that will be signed.
        /// </summary>
        /// <remarks>
        /// The script is sent in the old serialized form. The block carries the converted Carbon
        /// form, and that is the one the chain bills. The size is therefore measured on the
        /// converted form the node will produce. It is not measured on the bytes handed to
        /// sendRawTransaction.
        /// </remarks>
        /// <param name="nexus">Nexus name the script transaction targets.</param>
        /// <param name="chain">Chain name the script transaction targets.</param>
        /// <param name="script">The script as it will be signed, including its AllowGas call.</param>
        /// <param name="payload">
        /// The payload of the transaction. Null means the send path will put the wallet identifier
        /// there, and the estimate has to count the bytes that will really travel.
        /// </param>
        /// <param name="gasFromPublicKey">
        /// The public key of the account that signs and pays the gas. It fills the placeholder
        /// signature of the dry-run. Pass null to skip the Tier-2 refinement, and the estimate then
        /// stays a Tier-1 one.
        /// </param>
        /// <param name="kind">
        /// The kind of operation. It defaults to <see cref="NativeFeeKind.Script"/>, which gives a
        /// flat budget for the work of the script.
        /// Three calls carry a policy fee of the chain: RegisterName, CreateToken and
        /// CreateTokenSeries. A script that contains one of them has to pass its own kind. The
        /// policy fee is charged directly in kcal-base, and the Script kind does not model it at
        /// all. Pricing such a call as a plain script leaves the ceiling many times too low, and
        /// the chain then aborts the transaction.
        /// </param>
        /// <param name="parameters">
        /// The inputs that kind needs, such as the length of a name, the number of items, or the
        /// work allowance of the script. <see cref="NativeFeeParams.EnvelopeBytes"/> is overwritten
        /// with the size measured here.
        /// </param>
        public async Task<WalletFeeEstimate> EstimateScriptAsync(
            string nexus,
            string chain,
            byte[] script,
            byte[] payload,
            byte[] gasFromPublicKey,
            NativeFeeKind kind = NativeFeeKind.Script,
            NativeFeeParams parameters = null)
        {
            if (script == null)
            {
                throw new ArgumentNullException(nameof(script));
            }

            var snapshot = await _dryRun.RequireGasConfigAsync();
            var payloadBytes = _dryRun.ResolvePayload(payload);
            WalletFeeDryRun.RequirePayloadFits(payloadBytes);

            var converted = WalletFeeDryRun.BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            // The size is measured with an empty payload, then corrected by the payload's own byte
            // count.
            // A dapp can put any bytes in the payload, and SmallString holds that field as UTF-8
            // text. Bytes that are not valid UTF-8 would quietly change length on the way through
            // it, and the transaction would then be mispriced. An empty SmallString already writes
            // the length byte of the field, so only the payload bytes themselves are missing.
            var inputs = parameters ?? new NativeFeeParams();
            inputs.EnvelopeBytes = (uint)(SignedTxMsg.EnvelopeBytes(converted, WalletFeeDryRun.WitnessCount) + payloadBytes.Length);

            var tier1 = NativeFeeEstimator.EstimateNativeFee(kind, snapshot.Config, inputs);
            // The margin is applied before the script is built, because a script declares its own
            // ceiling and cannot be changed afterwards. BuildScriptWithGasAsync builds the final
            // script with this limit when the node does not price the script. When the node prices
            // it, the node's ceiling replaces this one.
            var estimate = WithOfferMargin(WalletFeeEstimate.FromScriptBudget(tier1.MaxGas, tier1.MaxData, tier1.ExpectedGasBill));

            if (gasFromPublicKey == null)
            {
                return estimate;
            }

            // Runs the dry-run on the converted form the node will execute. maxData is set to the
            // same value the node's converter uses for a script transaction, which is no limit at
            // all. A script sets no storage ceiling of its own.
            var probe = converted;
            probe.maxGas = DeclaredCeilingOf(script, estimate.MaxGas);
            probe.maxData = ulong.MaxValue;
            probe.expiry = WalletFeeDryRun.EstimateExpiryMs(snapshot);
            probe.payload = WalletFeeDryRun.PayloadForWire(payloadBytes);
            return await _dryRun.RefineWithTier2Async(estimate, probe, snapshot);
        }

        /// <summary>
        /// Returns the gas ceiling the script itself declares, or <paramref name="measured"/> when
        /// the script cannot be read.
        /// </summary>
        /// <remarks>
        /// The node builds the transaction from the script and takes the ceiling out of its
        /// AllowGas call. A dry-run envelope that states a different number is refused with a gas
        /// mismatch, and the wallet would read that refusal as a transaction that fails on-chain.
        /// The two numbers differ on every script the wallet sends. The script is built with the
        /// ceiling of the sizing pass, and the final script is a few bytes shorter, so the ceiling
        /// measured on it comes out lower.
        /// </remarks>
        private static ulong DeclaredCeilingOf(byte[] script, ulong measured)
        {
            return WalletFeeDryRun.TryReadScriptGasCeiling(script, out var declared) ? declared : measured;
        }

        /// <summary>
        /// Builds a script transaction with its gas ceiling, and prices it.
        /// </summary>
        /// <remarks>
        /// A script declares its ceiling in the <c>AllowGas</c> call it contains, so the ceiling
        /// has to be known before the final script is built. The script is built up to three times.
        /// The first build uses the widest gas limit that can exist, only to measure the size. Its
        /// size is an upper bound on the final script, because no real ceiling takes more bytes
        /// than that one. Tier-1 prices this build, with a flat allowance for the work of the
        /// script, because no formula says what a script will do.
        /// The second build is the question to the node, see
        /// <see cref="AskNodeForScriptCeilingAsync"/>. Its ceiling is the most the payer can offer,
        /// and the node's dry run of it says what the script really costs. That answer gives the
        /// ceiling of the third build and the numbers shown to the user.
        /// The third build is the script the user signs. It differs from the question only in the
        /// number of its limit, so a question the node priced is not followed by a second dry run.
        /// The third build is dry-run only when the question was not asked or the node expects the
        /// question to fail, because only that run gives the verdict of the script itself. When the
        /// node refused the question as too heavy, or gave no answer, the third build keeps the
        /// Tier-1 ceiling and no second request is made. When the node expected the question to
        /// fail and then gives no answer about the third build, the estimate keeps the question's
        /// verdict.
        /// </remarks>
        /// <param name="nexus">Nexus name the script transaction targets.</param>
        /// <param name="chain">Chain name the script transaction targets.</param>
        /// <param name="payload">Transaction payload, or null for the injected wallet identifier.</param>
        /// <param name="gasFromPublicKey">The public key of the account that pays the gas. It turns on the dry runs. Without it the estimate is Tier-1 alone.</param>
        /// <param name="buildScript">
        /// Builds the script from the gas price and the limit it has to pass to <c>AllowGas</c>.
        /// It is called up to three times, and it has to produce the same script every time, apart
        /// from those two values.
        /// </param>
        /// <param name="kind">See <see cref="EstimateScriptAsync"/>.</param>
        /// <param name="parameters">See <see cref="EstimateScriptAsync"/>.</param>
        /// <param name="fuelMoved">
        /// The KCAL the script itself takes from the payer, in kcal-base: the amount of a KCAL
        /// transfer or burn, zero for every other script. The question to the node offers the
        /// balance minus this amount, because the dry run holds the whole offer back before the
        /// script runs, and a script that then finds no KCAL to move cannot complete.
        /// </param>
        /// <param name="operationCount">
        /// How many operations the script performs, such as the NFTs it transfers. Without an
        /// answer from the node, a script of several operations is sent with a Tier-1 ceiling
        /// that was budgeted for one, and the confirmation then warns, see
        /// <see cref="WalletFeeEstimate.WarningKind.FeeNotConfirmed"/>.
        /// </param>
        public async Task<(byte[] Script, WalletFeeEstimate Estimate)> BuildScriptWithGasAsync(
            string nexus,
            string chain,
            byte[] payload,
            byte[] gasFromPublicKey,
            Func<BigInteger, BigInteger, byte[]> buildScript,
            NativeFeeKind kind = NativeFeeKind.Script,
            NativeFeeParams parameters = null,
            BigInteger fuelMoved = default,
            int operationCount = 1)
        {
            if (buildScript == null)
            {
                throw new ArgumentNullException(nameof(buildScript));
            }

            // The measuring pass is priced without Tier-2, which is what the null gas payer does.
            // This script is not the one that will be sent, so a dry-run of it would waste a
            // request. It could also abort, because the ceiling used here is absurdly large.
            var probe = buildScript(ProbeGasPrice, ProbeGasLimit);
            var sized = await EstimateScriptAsync(nexus, chain, probe, payload, null, kind, parameters);

            var (outcome, priced, questionAbortReason) = await AskNodeForScriptCeilingAsync(sized, nexus, chain, payload, gasFromPublicKey, buildScript, fuelMoved);
            switch (outcome)
            {
                case ScriptQuestion.Priced:
                    return (buildScript(priced.ScriptGasPrice, priced.ScriptGasLimit), priced);

                case ScriptQuestion.TooHeavy:
                    // The node refuses any script above its work budget, whatever the offer, so the
                    // final script would be refused the same way. The NFT services halve a group
                    // on this warning.
                    return (buildScript(sized.ScriptGasPrice, sized.ScriptGasLimit), sized.WithCannotEstimate());

                case ScriptQuestion.NoAnswer:
                    // The dry run has already sent the question twice. A request about the final
                    // script would wait for the same node.
                    return (buildScript(sized.ScriptGasPrice, sized.ScriptGasLimit), Unpriced(sized, operationCount));
            }

            // The question was not asked, or the node expects it to fail. Such an abort can come
            // from the question itself, for example from a cached balance above the real one, so
            // the final script is dry-run once for its own verdict. Its ceiling stays the one it was
            // built with, because that is the ceiling the script declares to the chain.
            var script = buildScript(sized.ScriptGasPrice, sized.ScriptGasLimit);
            var refined = await EstimateScriptAsync(nexus, chain, script, payload, gasFromPublicKey, kind, parameters);
            var verdict = sized.WithRefinedNumbers(refined);
            if (DryRunAnswered(refined))
            {
                return (script, verdict);
            }

            // The node gave no answer about the final script. When it expected the question to
            // fail, that verdict is the only thing it said about this script, so the user is shown
            // it and decides.
            return (script, outcome == ScriptQuestion.Aborted ? verdict.WithAbort(questionAbortReason) : Unpriced(verdict, operationCount));
        }

        // A Tier-1 estimate of a script is never exact, so for a script an exact estimate, a
        // verdict or a refusal can only have come from the node.
        private static bool DryRunAnswered(WalletFeeEstimate scriptEstimate)
        {
            return scriptEstimate.IsExact
                || scriptEstimate.Warning == WalletFeeEstimate.WarningKind.ExpectedToFail
                || scriptEstimate.Warning == WalletFeeEstimate.WarningKind.CannotEstimate;
        }

        // Marks a script that no dry run priced. It keeps the Tier-1 ceiling, and Tier-1 budgets the
        // work and the events of a script as for one operation. A script of several operations is
        // therefore sent only after the user was warned.
        private static WalletFeeEstimate Unpriced(WalletFeeEstimate tier1, int operationCount)
        {
            return operationCount > 1 ? tier1.WithFeeNotConfirmed() : tier1;
        }

        // What the question to the node about a script came back with.
        private enum ScriptQuestion
        {
            // No question was asked: there is no payer key or no balance provider, or nothing is
            // left to offer.
            NotAsked,

            // The node ran the script to the end and priced it.
            Priced,

            // The node ran the script and expects it to fail.
            Aborted,

            // The node refused to run the script, because it is above the node's work budget.
            TooHeavy,

            // The request failed, or the answer cannot be used.
            NoAnswer
        }

        /// <summary>
        /// Asks the node what a script costs. Returns what the node answered. When the node priced
        /// the script, it also returns the Tier-1 estimate of the script with the node's ceiling
        /// and the node's numbers in it. When the node expects the script to fail, it also returns
        /// the reason.
        /// </summary>
        /// <remarks>
        /// The node can only tell the bill of a run that completes, because a run that stops at
        /// its ceiling has not done the rest of the work. The dry run also holds the whole
        /// declared ceiling back from the payer's real balance before the script runs. So the
        /// question is asked with the most the payer can offer: the liquid KCAL balance, minus the
        /// KCAL the script itself moves. The envelope of the question carries placeholder
        /// signatures. It is never signed and never sent.
        /// The node's recommendation is the bill with its own margin on top. The user's margin is
        /// added to that, as on every other offer. The ceiling is never above the offer of the
        /// question: the run completed with that offer, so the offer covers the bill, and the
        /// payer holds it. A larger ceiling could not be held back from the balance.
        /// The final script's limit is therefore never a longer number than the question's, and
        /// the question's bill is an upper bound of the final bill. The numbers are marked as a
        /// bound.
        /// </remarks>
        private async Task<(ScriptQuestion Outcome, WalletFeeEstimate Priced, string AbortReason)> AskNodeForScriptCeilingAsync(WalletFeeEstimate sized,
            string nexus, string chain, byte[] payload, byte[] gasFromPublicKey, Func<BigInteger, BigInteger, byte[]> buildScript,
            BigInteger fuelMoved)
        {
            if (gasFromPublicKey == null || _availableFuel == null)
            {
                return (ScriptQuestion.NotAsked, null, null);
            }

            var offer = _availableFuel() - fuelMoved;
            if (offer <= 0)
            {
                // Nothing is left to pay the gas with. The dry run of the final script says so.
                return (ScriptQuestion.NotAsked, null, null);
            }

            var snapshot = await _dryRun.RequireGasConfigAsync();
            // The chain rejects a price times limit above INT64_MAX, see ProbeGasLimit.
            offer = BigInteger.Min(offer, ProbeGasLimit);
            var script = buildScript(ProbeGasPrice, offer);
            var probe = WalletFeeDryRun.BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            probe.maxGas = (ulong)offer;
            probe.maxData = ulong.MaxValue;
            probe.expiry = WalletFeeDryRun.EstimateExpiryMs(snapshot);
            probe.payload = WalletFeeDryRun.PayloadForWire(_dryRun.ResolvePayload(payload));

            var (result, tooHeavy) = await _dryRun.TryDryRunAsync(probe, snapshot);
            if (tooHeavy)
            {
                return (ScriptQuestion.TooHeavy, null, null);
            }

            if (result == null)
            {
                return (ScriptQuestion.NoAnswer, null, null);
            }

            if (result.WouldAbort)
            {
                Log.Write($"The node's dry run of the script with the largest offer did not complete, the final script is dry-run for its own verdict: {result.AbortReason}");
                return (ScriptQuestion.Aborted, null, result.AbortReason);
            }

            var recommended = WalletFeeDryRun.ParseU64OrZero(result.RecommendedMaxGas);
            if (recommended == 0)
            {
                return (ScriptQuestion.NoAnswer, null, null);
            }

            try
            {
                var quote = result.ToFeeQuote();
                var margin = OfferMarginPercent;
                var raised = margin > 0 ? WalletFeeEstimate.Raise(recommended, margin) : recommended;
                var ceiling = Math.Min(raised, (ulong)offer);
                return (ScriptQuestion.Priced, sized.WithGasCeiling(ceiling)
                    .WithUpperBound(quote.ExpectedGasBill, WalletFeeDryRun.ParseU64OrZero(result.DataEscrowAtoms), WalletFeeDryRun.ParseU64OrZero(result.DataRefundAtoms)), null);
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"Tier-2 estimate response malformed, keeping the Tier-1 ceiling: {ex.Message}");
                return (ScriptQuestion.NoAnswer, null, null);
            }
        }

        /// <summary>
        /// Returns the Tier-1 inputs for a script that writes new storage, such as a transfer or a
        /// burn of several NFTs.
        /// </summary>
        /// <remarks>
        /// <paramref name="storageQuanta"/> is how much new storage the script writes. The chain
        /// measures storage in blocks of 1024 bytes, which it calls quanta, and a small row takes
        /// one block. The caller has to state the number, because the flat budget cannot see what
        /// the script does. The chain bills it as part of the block data. A script transaction sets
        /// no storage ceiling of its own. The rows it writes are still billed. The SDK budgets 4
        /// blocks when nobody states a number.
        /// The work and the events of the script keep the SDK's flat allowance, which was sized for
        /// a script that does one thing. These inputs decide the ceiling when the node does not
        /// price the script: it gives no answer, it refuses the script as too heavy, its dry run of
        /// the largest offer aborts, or it is not asked. Otherwise the ceiling comes from the node,
        /// see <see cref="BuildScriptWithGasAsync"/>.
        /// </remarks>
        public static NativeFeeParams ForScriptStorage(uint storageQuanta)
        {
            return new NativeFeeParams
            {
                ScriptStorageQuanta = storageQuanta
            };
        }
    }
}
