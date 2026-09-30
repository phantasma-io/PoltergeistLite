using System;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.Unity.Core.Logging;
using PhantasmaPhoenix.VM;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Produces fee ceilings and expected costs for the two transaction shapes the wallet can send.
    /// </summary>
    /// <remarks>
    /// The user chooses the shape, through Settings.useVmTransactions. The chain prices the two
    /// shapes in different ways, so each one has its own entry point here.
    /// <list type="bullet">
    /// <item>Carbon transactions declare their own <c>TxMsg.maxGas</c> / <c>TxMsg.maxData</c>.</item>
    /// <item>Script transactions declare nothing directly: the node parses the script's
    /// <c>gas.AllowGas(from, to, price, limit)</c> call and derives <c>maxGas = price * limit</c>
    /// from it, so the estimate has to be known before the script is built.</item>
    /// </list>
    /// Estimation policy. Ceilings ALWAYS come from the Tier-1 SDK planner. The planner reads the
    /// operation out of the message and prices it with the chain's own formula.
    /// A Carbon message is priced without a network call, against the cached chain config. An NFT
    /// burn is the one exception. What a burned NFT holds is not in the message, so the node reads
    /// it.
    /// The offer carries no padding. A fact the plan had to assume is priced at the value that
    /// costs more, and the chain returns whatever the settled bill does not use.
    /// When the node serves the Tier-2 estimate service, the envelope just built is also dry-run
    /// against the chain as it is now. That sharpens the numbers shown to the user, and it catches
    /// a transaction that would abort before anything is signed. Tier-2 never moves the ceilings.
    /// This class never branches on the gas model version for pricing. It hands the live chain
    /// config to the SDK, and the SDK applies the formula that config selects.
    /// </remarks>
    public sealed class WalletFeeEstimator
    {
        // The wallet signs every transaction it builds with exactly one key. The account that
        // sends always pays the gas itself, so the wallet never builds a transaction that needs a
        // second signature from a separate gas payer.
        private const int WitnessCount = 1;

        // The largest payload a transaction can carry. A node running the current rules rejects a
        // script transaction whose payload is longer. An older node cuts it to this size instead,
        // and then mines something the sender never signed. The wallet refuses such a payload, so
        // it behaves the same way against both nodes.
        private const int MaxPayloadBytes = 255;

        // The gas values used to measure a script in BuildScriptWithGasAsync. The limit is the
        // largest number the chain accepts, because it rejects a price times limit above INT64_MAX.
        // No real ceiling therefore takes more bytes than this one.
        private static readonly BigInteger ProbeGasPrice = BigInteger.One;
        private static readonly BigInteger ProbeGasLimit = long.MaxValue;

        // The lifetime given to the copy used for the dry-run. Without it the simulation would
        // reject the transaction as expired. It is cut down to the expiry window of the chain if
        // that window is shorter. The real transaction gets its expiry when it is signed, not here.
        private static readonly TimeSpan EstimateExpiry = TimeSpan.FromMinutes(5);

        // The provider object lives as long as the AccountManager. A change of endpoint clears
        // what it holds and does not replace the object. The API is looked up on every call,
        // because UpdateAPIs replaces that object.
        private readonly WalletGasConfigProvider _gasConfig;
        private readonly Func<PhantasmaAPI> _apiProvider;
        private readonly Func<string> _walletIdentifier;

        // The margin the user set, read on every estimate. It is zero unless someone changed it.
        private readonly Func<int> _offerMarginPercent;

        // A hook for the tests. EditMode tests put a prepared answer here in place of the real
        // Tier-2 request. They can then run the refine, abort and mute paths without a network.
        private readonly Func<string, Task<EstimateTransactionResult>> _estimateTransactionOverride;

        public WalletFeeEstimator(WalletGasConfigProvider gasConfig,
            Func<PhantasmaAPI> apiProvider,
            Func<string> walletIdentifier,
            Func<string, Task<EstimateTransactionResult>> estimateTransactionOverride = null,
            Func<int> offerMarginPercent = null)
        {
            _gasConfig = gasConfig ?? throw new ArgumentNullException(nameof(gasConfig));
            if (apiProvider == null && estimateTransactionOverride == null)
            {
                throw new ArgumentNullException(nameof(apiProvider));
            }

            _apiProvider = apiProvider;
            _walletIdentifier = walletIdentifier ?? throw new ArgumentNullException(nameof(walletIdentifier));
            _estimateTransactionOverride = estimateTransactionOverride;
            _offerMarginPercent = offerMarginPercent;
        }

        // Raises the offer of a transaction the wallet builds itself by the user's margin. A
        // transaction a dapp built keeps the ceilings the dapp chose, so this is never applied to
        // one.
        private WalletFeeEstimate WithOfferMargin(WalletFeeEstimate estimate)
        {
            return estimate.WithOfferMargin(_offerMarginPercent == null ? 0 : _offerMarginPercent());
        }

        /// <summary>
        /// Returns the reason a payload cannot be sent, or null when it fits the transaction.
        /// </summary>
        /// <remarks>
        /// The payload is part of what the sender signs. A transaction that carries more than the
        /// field holds is refused before anything is priced or signed.
        /// </remarks>
        public static string DescribeOversizedPayload(byte[] payload)
        {
            if (payload == null || payload.Length <= MaxPayloadBytes)
            {
                return null;
            }

            return $"The payload of this transaction is {payload.Length} bytes. A transaction carries at most {MaxPayloadBytes}.";
        }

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
            var snapshot = await RequireGasConfigAsync();
            var plan = FeePlanner.Plan(tx, snapshot.Config, PlanOptionsFor(tx, options));
            var estimate = WithOfferMargin(WalletFeeEstimate.FromPlan(plan));
            return await RefineWithTier2Async(estimate, ProbeFor(tx, plan, estimate, snapshot), snapshot);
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

            var snapshot = await RequireGasConfigAsync();
            var plan = await PlanThroughNodeAsync(tx, keys);
            var estimate = WithOfferMargin(WalletFeeEstimate.FromPlan(plan));
            return await RefineWithTier2Async(estimate, ProbeFor(tx, plan, estimate, snapshot), snapshot);
        }

        /// <summary>
        /// Returns the planning options this message needs. The caller's own object is not changed.
        /// </summary>
        /// <remarks>
        /// Four message types choose their own signatures: Call, Call_Multi, Trade and Phantasma.
        /// The planner refuses to price one of them until it is told how many signatures it will
        /// carry. Every other type fixes its signatures in the message. A count passed for one of
        /// those could only contradict the message, so the planner rejects it.
        /// The wallet signs its own transactions with one key. The rule therefore lives here once,
        /// and no call site has to know it.
        /// </remarks>
        private static FeePlanOptions PlanOptionsFor(in TxMsg tx, FeePlanOptions options)
        {
            var planned = options?.Clone() ?? new FeePlanOptions();
            if (!planned.WitnessCount.HasValue && SignedTxMsg.RequiredWitnesses(tx) == null)
            {
                planned.WitnessCount = WitnessCount;
            }

            return planned;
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
            probe.expiry = EstimateExpiryMs(snapshot);
            return probe;
        }

        // Asks the node to price the message. The node reads the gas config and what every burned
        // NFT holds. Nothing is signed.
        private Task<FeePlan> PlanThroughNodeAsync(TxMsg tx, IKeyPair[] keys)
        {
            // The constructor allows the API to be left out, because a caller that only needs the
            // offline estimate never reaches this method. Such a caller asking for an NFT burn has
            // to read what it did wrong, not a null reference.
            var api = _apiProvider?.Invoke();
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

            var snapshot = await RequireGasConfigAsync();
            var payloadBytes = ResolvePayload(payload);
            RequirePayloadFits(payloadBytes);

            var converted = BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            // The size is measured with an empty payload, then corrected by the payload's own byte
            // count.
            // A dapp can put any bytes in the payload, and SmallString holds that field as UTF-8
            // text. Bytes that are not valid UTF-8 would quietly change length on the way through
            // it, and the transaction would then be mispriced. An empty SmallString already writes
            // the length byte of the field, so only the payload bytes themselves are missing.
            var inputs = parameters ?? new NativeFeeParams();
            inputs.EnvelopeBytes = (uint)(SignedTxMsg.EnvelopeBytes(converted, WitnessCount) + payloadBytes.Length);

            var tier1 = NativeFeeEstimator.EstimateNativeFee(kind, snapshot.Config, inputs);
            // The margin is applied before the script is built, because a script declares its own
            // ceiling and cannot be changed afterwards. BuildScriptWithGasAsync takes the limit for
            // the final script from this estimate.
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
            probe.expiry = EstimateExpiryMs(snapshot);
            probe.payload = PayloadForWire(payloadBytes);
            return await RefineWithTier2Async(estimate, probe, snapshot);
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
            return TryReadScriptGasCeiling(script, out var declared) ? declared : measured;
        }

        /// <summary>
        /// Builds a script transaction with a gas ceiling that covers its own size.
        /// </summary>
        /// <remarks>
        /// A script declares its ceiling in the <c>AllowGas</c> call it contains. The ceiling
        /// depends on how large the script turns out to be, so the script has to be built twice.
        /// The first build uses the widest gas limit that can exist. Its size is therefore an upper
        /// bound on the final script, because the real ceiling never takes more bytes than that
        /// one. The second build can only make the script smaller, and an estimate taken on the
        /// larger one can never come out below the real bill.
        /// </remarks>
        /// <param name="nexus">Nexus name the script transaction targets.</param>
        /// <param name="chain">Chain name the script transaction targets.</param>
        /// <param name="payload">Transaction payload, or null for the injected wallet identifier.</param>
        /// <param name="gasFromPublicKey">The public key of the account that pays the gas. It turns on the Tier-2 dry-run of the final script.</param>
        /// <param name="buildScript">
        /// Builds the script from the gas price and the limit it has to pass to <c>AllowGas</c>.
        /// It is called twice, and it has to produce the same script both times, apart from those
        /// two values.
        /// </param>
        /// <param name="kind">See <see cref="EstimateScriptAsync"/>.</param>
        /// <param name="parameters">See <see cref="EstimateScriptAsync"/>.</param>
        public async Task<(byte[] Script, WalletFeeEstimate Estimate)> BuildScriptWithGasAsync(
            string nexus,
            string chain,
            byte[] payload,
            byte[] gasFromPublicKey,
            Func<BigInteger, BigInteger, byte[]> buildScript,
            NativeFeeKind kind = NativeFeeKind.Script,
            NativeFeeParams parameters = null)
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

            // The final script is the one the user signs, so it is estimated for real, with Tier-2.
            // Its ceiling stays the one it was built with, because that is the ceiling the script
            // declares to the chain. Only the expected numbers come from this second pass.
            var script = buildScript(sized.ScriptGasPrice, sized.ScriptGasLimit);
            var refined = await EstimateScriptAsync(nexus, chain, script, payload, gasFromPublicKey, kind, parameters);
            return (script, sized.WithRefinedNumbers(refined));
        }

        /// <summary>
        /// Asks the node to dry-run the transaction and puts its exact numbers into the Tier-1
        /// estimate. Any failure leaves the Tier-1 numbers as they are. Tier-2 only sharpens them,
        /// and a node without a query plane is not meant to serve it at all.
        /// </summary>
        private async Task<WalletFeeEstimate> RefineWithTier2Async(WalletFeeEstimate tier1, TxMsg probe, WalletGasConfigSnapshot snapshot)
        {
            // A chain older than gas model v2 answers this endpoint with an error by design, so
            // the request is skipped. This asks whether the service exists. It does not change how
            // a fee is computed.
            if (snapshot.GasModelVersion < 2 || !_gasConfig.ShouldTryEstimateService)
            {
                return tier1;
            }

            string txData;
            try
            {
                var signed = new SignedTxMsg { msg = probe, witnesses = DummyWitnessesFor(probe) };
                txData = Base16.Encode(CarbonBlob.Serialize(signed));
            }
            catch (Exception ex)
            {
                // The placeholder builder does not know every transaction type a dapp can send.
                // An unknown one is not worth failing the whole quote over.
                Log.WriteWarning($"Tier-2 estimate skipped: cannot build a dummy-signed envelope: {ex.Message}");
                return tier1;
            }

            EstimateTransactionResult result;
            try
            {
                result = await EstimateTransactionAsync(txData);
            }
            catch (Exception ex)
            {
                // A 503 means the node has no query plane, and a 400 means the node is older than
                // the estimate service. Both stay true for that endpoint, so further attempts are
                // muted for a while. Otherwise every quote would pay for a request that cannot
                // succeed. A failure that is only temporary recovers on the same schedule.
                _gasConfig.ReportEstimateServiceFailure();
                Log.Write($"Tier-2 estimate unavailable, using Tier-1 numbers: {ex.Message}");
                return tier1;
            }

            if (result.WouldAbort)
            {
                // The verdict travels on with the estimate and is shown where the user confirms.
                // It is written to the log here, once per quote.
                Log.Write($"Tier-2 dry-run says this transaction would fail on-chain: {result.AbortReason}");
                return tier1.WithAbort(result.AbortReason);
            }

            try
            {
                var exact = result.ToFeeQuote();
                return tier1.WithExact(exact.ExpectedGasBill,
                    ParseU64OrZero(result.DataEscrowAtoms),
                    ParseU64OrZero(result.DataRefundAtoms));
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"Tier-2 estimate response malformed, using Tier-1 numbers: {ex.Message}");
                return tier1;
            }
        }

        private Task<EstimateTransactionResult> EstimateTransactionAsync(string txData)
        {
            if (_estimateTransactionOverride != null)
            {
                return _estimateTransactionOverride(txData);
            }

            var api = _apiProvider();
            if (api == null)
            {
                throw new InvalidOperationException("Phantasma API is not available yet.");
            }

            // One retry. The estimate service answers 503 while its query node is still
            // starting, and that state passes by itself, so one repeat is enough.
            return AsyncPhantasma.FromApi<EstimateTransactionResult>(
                (onSuccess, onError) => api.EstimateTransaction(
                    txData,
                    onSuccess,
                    onError,
                    timeout: NetworkRetryPolicy.BlockingRequestTimeoutSeconds,
                    retries: 1),
                CancellationToken.None);
        }

        /// <summary>
        /// Returns placeholder signatures for the dry-run, in the right number and of the right
        /// length. The simulation does not check signatures. It does depend on the size of the
        /// transaction, because the bill follows that size, so the size has to match the signed
        /// transaction exactly. SignedTxMsg throws while it serializes if the signatures are not
        /// the ones this transaction type allows.
        /// </summary>
        private static Witness[] DummyWitnessesFor(in TxMsg tx)
        {
            var zeroSignature = new Bytes64(new byte[64]);
            switch (tx.type)
            {
                case TxTypes.TransferFungible_GasPayer:
                case TxTypes.TransferNonFungible_Single_GasPayer:
                case TxTypes.TransferNonFungible_Multi_GasPayer:
                case TxTypes.BurnFungible_GasPayer:
                case TxTypes.BurnNonFungible_GasPayer:
                    // Two signatures. One is the account that pays the gas. The other is the owner
                    // of the token, whose address sits inside the message of this type. The wallet
                    // never builds such a transaction. A dapp can send one.
                    return new[]
                    {
                        new Witness { address = tx.gasFrom, signature = zeroSignature },
                        new Witness { address = GasPayerVariantFrom(tx), signature = zeroSignature }
                    };
                default:
                    // One signature. For the plain transaction types SignedTxMsg requires its
                    // address to be the account that pays the gas. The types that carry a list of
                    // signatures, which are Call, Call_Multi, Trade and Phantasma, hold the same
                    // single entry when the wallet is the only signer.
                    return new[] { new Witness { address = tx.gasFrom, signature = zeroSignature } };
            }
        }

        private static Bytes32 GasPayerVariantFrom(in TxMsg tx)
        {
            switch (tx.type)
            {
                case TxTypes.TransferFungible_GasPayer: return ((TxMsgTransferFungible_GasPayer)tx.msg).from;
                case TxTypes.TransferNonFungible_Single_GasPayer: return ((TxMsgTransferNonFungible_Single_GasPayer)tx.msg).from;
                case TxTypes.TransferNonFungible_Multi_GasPayer: return ((TxMsgTransferNonFungible_Multi_GasPayer)tx.msg).from;
                case TxTypes.BurnFungible_GasPayer: return ((TxMsgBurnFungible_GasPayer)tx.msg).from;
                case TxTypes.BurnNonFungible_GasPayer: return ((TxMsgBurnNonFungible_GasPayer)tx.msg).from;
                default: throw new ArgumentOutOfRangeException(nameof(tx), $"{tx.type} has no gas-payer variant");
            }
        }

        private TxMsg BuildConvertedScriptTx(string nexus, string chain, byte[] script, byte[] gasFromPublicKey)
        {
            return new TxMsg
            {
                type = TxTypes.Phantasma,
                // TxMsg is a struct. A field left unset therefore holds default(Bytes32), and the
                // byte array inside it is null. The constructor that would allocate the 32 zero
                // bytes does not run for a field that was only zeroed. Serializing that throws, so
                // gasFrom is assigned here on purpose, exactly as TxMsg.FromPhantasmaRaw does.
                // For measuring the size the value does not matter, because the field always takes
                // 32 bytes. For the Tier-2 dry-run it has to be the real signer, so that the payer
                // named in the script's AllowGas call matches a signature.
                gasFrom = gasFromPublicKey != null ? new Bytes32(gasFromPublicKey) : Bytes32.Empty,
                payload = SmallString.Empty,
                msg = new TxMsgPhantasma
                {
                    nexus = new SmallString(nexus ?? string.Empty),
                    chain = new SmallString(chain ?? string.Empty),
                    script = script
                }
            };
        }

        // Returns the bytes the send path will really attach. AccountManager.SignAndSendTransaction
        // puts the wallet identifier there when the caller passes no payload, so a null here must
        // be priced as those bytes, not as zero.
        private byte[] ResolvePayload(byte[] payload)
        {
            return payload ?? Encoding.UTF8.GetBytes(_walletIdentifier() ?? string.Empty);
        }

        // The copy used for the dry-run needs the payload as a SmallString. Bytes that are not
        // valid UTF-8 can change length on the way through it. The size measured above avoids that
        // on purpose, by counting the raw bytes. For the wallet's own identifier, which is plain
        // ASCII, the conversion is exact. For an unusual dapp payload it can be off by a few bytes,
        // and only on a number shown to the user, never on a ceiling.
        // The payload was checked against the field size before this point, so nothing is cut here.
        private static SmallString PayloadForWire(byte[] payloadBytes)
        {
            if (payloadBytes.Length == 0)
            {
                return SmallString.Empty;
            }

            return SmallString.FromBytes(payloadBytes, 0, payloadBytes.Length);
        }

        // Refuses a payload the transaction cannot carry. A script that cannot be read is refused
        // the same way, because both are the caller handing over something unusable. The name of
        // the argument is left out, because the draft builders show this message to the user.
        private static void RequirePayloadFits(byte[] payloadBytes)
        {
            var tooLong = DescribeOversizedPayload(payloadBytes);
            if (tooLong != null)
            {
                throw new ArgumentException(tooLong);
            }
        }

        private static long EstimateExpiryMs(WalletGasConfigSnapshot snapshot)
        {
            var lifetime = EstimateExpiry <= snapshot.ExpiryWindow ? EstimateExpiry : snapshot.ExpiryWindow;
            return DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeMilliseconds();
        }

        private static ulong ParseU64OrZero(string value)
        {
            return ulong.TryParse(value, out var parsed) ? parsed : 0;
        }

        /// <summary>
        /// Quotes a Carbon transaction a dapp sent. The dapp's own ceilings are never changed. This
        /// only produces the numbers shown on the prompt that asks the user to allow it.
        /// </summary>
        /// <remarks>
        /// A message whose operation the planner knows is priced with that operation. Pricing one
        /// as a plain script sets its policy fee to zero, so a call that carries such a fee would
        /// be quoted far below what the chain settles.
        /// A Call, a Trade or a script cannot be priced here at all, because the wallet cannot see
        /// what someone else's code does. Their quote is the ceiling the transaction itself
        /// declares, shown with "up to" in front, until the Tier-2 dry-run sharpens it.
        /// </remarks>
        public async Task<WalletFeeEstimate> EstimateDappCarbonAsync(TxMsg tx)
        {
            var snapshot = await RequireGasConfigAsync();

            // The ceilings shown are the dapp's own, because those are the ones the chain will
            // enforce. They are also the ones checked against the balance. The plan only sharpens
            // the expected bill.
            var quote = WalletFeeEstimate.FromDeclaredCeilings(tx.maxGas, tx.maxData);
            if (TryPlanOffline(tx, snapshot, out var plan))
            {
                quote = quote.WithExpectedBill(plan.ExpectedGasBill);
            }

            // Runs the dry-run on the transaction exactly as the dapp built it, with its own
            // ceilings and its own expiry.
            return await RefineWithTier2Async(quote, tx, snapshot);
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
        /// "up to" in front, and the Tier-2 dry-run sharpens them where the node serves one.
        /// </remarks>
        private static bool TryPlanOffline(in TxMsg tx, WalletGasConfigSnapshot snapshot, out FeePlan plan)
        {
            try
            {
                plan = FeePlanner.Plan(tx, snapshot.Config, PlanOptionsFor(tx, null));
                return true;
            }
            catch (Exception ex)
            {
                Log.Write($"A dapp transaction could not be priced offline, showing its declared ceilings: {ex.Message}");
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

            var payloadBytes = ResolvePayload(payload);
            RequirePayloadFits(payloadBytes);

            var snapshot = await RequireGasConfigAsync();
            if (!TryReadScriptGasCeiling(script, out var declaredMaxGas))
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

            var probe = BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            probe.maxGas = declaredMaxGas;
            probe.maxData = ulong.MaxValue;
            probe.expiry = EstimateExpiryMs(snapshot);
            probe.payload = PayloadForWire(payloadBytes);
            return await RefineWithTier2Async(quote, probe, snapshot);
        }

        /// <summary>
        /// Reads the gas ceiling a script declares in its AllowGas call. While the node converts
        /// the transaction, it takes maxGas from that same call, as price times limit.
        /// </summary>
        private static bool TryReadScriptGasCeiling(byte[] script, out ulong maxGas)
        {
            maxGas = 0;
            try
            {
                var calls = DisasmUtils.ExtractMethodCalls(script, DisasmUtils.GetDefaultDisasmTable());
                foreach (var call in calls)
                {
                    if (!"gas".Equals(call.ContractName, StringComparison.OrdinalIgnoreCase) ||
                        !"AllowGas".Equals(call.MethodName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var price = call.Arguments[2].AsNumber();
                    var limit = call.Arguments[3].AsNumber();
                    var product = price * limit;
                    if (product < 0 || product > ulong.MaxValue)
                    {
                        return false;
                    }

                    maxGas = (ulong)product;
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                // A script from someone else can contain calls this table does not know. That
                // limits what the wallet can quote. It is not an error worth failing the prompt
                // over.
                Log.Write($"Cannot read the AllowGas ceiling of a dapp script: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Returns the inputs for a script that repeats one token operation, such as a transfer or
        /// a burn of several NFTs. The SDK's Script kind gives a flat allowance, and that allowance
        /// was sized for scripts that do one thing. A script that repeats an operation has to raise
        /// it. Otherwise the ceiling comes out too low and the chain aborts the transaction.
        /// </summary>
        /// <remarks>
        /// Each operation after the first adds a fixed number of units for its own work and the
        /// two token events it writes. A script has no closed-form price, so this allowance is the
        /// only thing that keeps the offer of a batch above its bill. Budgeting too much only
        /// raises the offer, and the extra is refunded.
        /// <paramref name="storageQuanta"/> is how much new storage the script writes. The chain
        /// measures storage in blocks of 1024 bytes, which it calls quanta, and a small row takes
        /// one block. The caller has to state the number, because the flat budget cannot see what
        /// the script does. The chain bills it as part of the block data. A script transaction sets
        /// no storage ceiling of its own. The rows it writes are still billed. The SDK budgets 4
        /// blocks when nobody states a number.
        /// </remarks>
        public static NativeFeeParams ForScriptOperations(int operationCount, uint storageQuanta)
        {
            var extraOperations = Math.Max(0, operationCount - 1);
            return new NativeFeeParams
            {
                ScriptStorageQuanta = storageQuanta,
                ScriptUnitsAllowance = 5000UL + 3000UL * (ulong)extraOperations
            };
        }

        private Task<WalletGasConfigSnapshot> RequireGasConfigAsync()
        {
            return _gasConfig.GetAsync();
        }
    }
}
