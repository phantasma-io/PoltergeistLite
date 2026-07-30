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
        // The wallet signs every transaction it builds with exactly one key: the sending account is
        // always its own gas payer, so no _GasPayer variant with a second witness is ever produced.
        private const uint WitnessCount = 1;

        // The witness array is written with a 4-byte count prefix ahead of its entries.
        private const uint WitnessArrayLengthPrefixBytes = 4;

        // The node keeps at most this many payload bytes when converting a script transaction, so
        // anything beyond never reaches the block and must not be billed.
        private const int MaxPayloadBytesOnWire = 255;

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

        // A hook for the tests. EditMode tests put a prepared answer here in place of the real
        // Tier-2 request. They can then run the refine, abort and mute paths without a network.
        private readonly Func<string, Task<EstimateTransactionResult>> _estimateTransactionOverride;

        public WalletFeeEstimator(WalletGasConfigProvider gasConfig,
            Func<PhantasmaAPI> apiProvider,
            Func<string> walletIdentifier,
            Func<string, Task<EstimateTransactionResult>> estimateTransactionOverride = null)
        {
            _gasConfig = gasConfig ?? throw new ArgumentNullException(nameof(gasConfig));
            if (apiProvider == null && estimateTransactionOverride == null)
            {
                throw new ArgumentNullException(nameof(apiProvider));
            }

            _apiProvider = apiProvider;
            _walletIdentifier = walletIdentifier ?? throw new ArgumentNullException(nameof(walletIdentifier));
            _estimateTransactionOverride = estimateTransactionOverride;
        }

        /// <summary>
        /// Estimates a native Carbon transaction. The ceilings go straight into
        /// <c>TxMsg.maxGas</c> and <c>TxMsg.maxData</c>.
        /// </summary>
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
        public async Task<WalletFeeEstimate> EstimateCarbonAsync(TxMsg tx, NativeFeeKind kind, NativeFeeParams parameters = null)
        {
            var snapshot = await RequireGasConfigAsync();
            var inputs = parameters ?? new NativeFeeParams();
            inputs.EnvelopeBytes = EnvelopeBytesFor(tx.type, CarbonBlob.Serialize(tx).Length);

            var tier1 = NativeFeeEstimator.EstimateNativeFee(kind, snapshot.Config, inputs);
            var estimate = WalletFeeEstimate.FromTier1(tier1.MaxGas, tier1.MaxData, tier1.ExpectedGasBill);

            // The dry-run copy carries the Tier-1 ceilings and a valid expiry; the caller's
            // instance is left untouched so the send path stamps its own values.
            var probe = tx;
            probe.maxGas = tier1.MaxGas;
            probe.maxData = tier1.MaxData;
            probe.expiry = EstimateExpiryMs(snapshot);
            return await RefineWithTier2Async(estimate, probe, snapshot);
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

            var converted = BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            // Serialized with an empty payload, then corrected by the payload's own byte count.
            // The payload can be arbitrary dapp bytes, and SmallString models the field as a UTF-8
            // string: round-tripping non-UTF-8 bytes through it would silently change their length
            // and misprice the transaction. Serializing an empty SmallString already emits the
            // field's length byte, so only the payload bytes themselves are missing.
            var messageLength = CarbonBlob.Serialize(converted).Length + Math.Min(payloadBytes.Length, MaxPayloadBytesOnWire);

            var inputs = parameters ?? new NativeFeeParams();
            inputs.EnvelopeBytes = EnvelopeBytesFor(TxTypes.Phantasma, messageLength);

            var tier1 = NativeFeeEstimator.EstimateNativeFee(kind, snapshot.Config, inputs);
            var estimate = WalletFeeEstimate.FromTier1(tier1.MaxGas, tier1.MaxData, tier1.ExpectedGasBill);

            if (gasFromPublicKey == null)
            {
                return estimate;
            }

            // Runs the dry-run on the converted form the node will execute. maxData is set to the
            // same value the node's converter uses for a script transaction, which is no limit at
            // all. A script sets no storage ceiling of its own.
            var probe = converted;
            probe.maxGas = tier1.MaxGas;
            probe.maxData = ulong.MaxValue;
            probe.expiry = EstimateExpiryMs(snapshot);
            probe.payload = PayloadForWire(payloadBytes);
            return await RefineWithTier2Async(estimate, probe, snapshot);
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
            var estimate = await EstimateScriptAsync(nexus, chain, script, payload, gasFromPublicKey, kind, parameters);
            return (script, estimate);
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
                return tier1.WithAbort(result.AbortReason);
            }

            try
            {
                var exact = result.ToFeeEstimate();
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
        private static SmallString PayloadForWire(byte[] payloadBytes)
        {
            if (payloadBytes.Length == 0)
            {
                return SmallString.Empty;
            }

            var length = Math.Min(payloadBytes.Length, MaxPayloadBytesOnWire);
            return SmallString.FromBytes(payloadBytes, 0, length);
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

            WalletFeeEstimate quote;
            if (TryMapNativeKind(tx, out var kind, out var parameters))
            {
                parameters.EnvelopeBytes = EnvelopeBytesFor(tx.type, CarbonBlob.Serialize(tx).Length);
                var tier1 = NativeFeeEstimator.EstimateNativeFee(kind, snapshot.Config, parameters);
                // The bill prediction is Tier-1's, but the ceilings reported (and pre-checked
                // against balances) are the dapp's own - those are what the chain will enforce.
                quote = WalletFeeEstimate.FromDeclaredCeilings(tx.maxGas, tx.maxData)
                    .WithExpectedBill(tier1.ExpectedGasBill);
            }
            else
            {
                quote = WalletFeeEstimate.FromDeclaredCeilings(tx.maxGas, tx.maxData);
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
        /// <param name="gasFromPublicKey">Public key of the account that will sign (enables the Tier-2 dry-run).</param>
        public async Task<WalletFeeEstimate> EstimateDappScriptAsync(string nexus, string chain, byte[] script, byte[] payload, byte[] gasFromPublicKey)
        {
            if (script == null)
            {
                throw new ArgumentNullException(nameof(script));
            }

            var snapshot = await RequireGasConfigAsync();
            if (!TryReadScriptGasCeiling(script, out var declaredMaxGas))
            {
                return null;
            }

            // A script transaction sets no storage ceiling of its own, because the node converts
            // it with maxData left unlimited. The declared bound therefore covers gas alone.
            var quote = WalletFeeEstimate.FromDeclaredCeilings(declaredMaxGas, 0);
            if (gasFromPublicKey == null)
            {
                return quote;
            }

            var probe = BuildConvertedScriptTx(nexus, chain, script, gasFromPublicKey);
            probe.maxGas = declaredMaxGas;
            probe.maxData = ulong.MaxValue;
            probe.expiry = EstimateExpiryMs(snapshot);
            probe.payload = PayloadForWire(ResolvePayload(payload));
            return await RefineWithTier2Async(quote, probe, snapshot);
        }

        /// <summary>
        /// Maps a typed native Carbon message to its fee kind and per-operation inputs. False for
        /// the shapes whose cost depends on foreign code (Call, Call_Multi, Trade, scripts).
        /// </summary>
        private static bool TryMapNativeKind(in TxMsg tx, out NativeFeeKind kind, out NativeFeeParams parameters)
        {
            switch (tx.type)
            {
                case TxTypes.TransferFungible:
                case TxTypes.TransferFungible_GasPayer:
                    kind = NativeFeeKind.TransferFungible;
                    parameters = new NativeFeeParams();
                    return true;
                case TxTypes.TransferNonFungible_Single:
                case TxTypes.TransferNonFungible_Single_GasPayer:
                    kind = NativeFeeKind.TransferNonFungible;
                    parameters = new NativeFeeParams();
                    return true;
                case TxTypes.TransferNonFungible_Multi:
                    kind = NativeFeeKind.TransferNonFungible;
                    parameters = new NativeFeeParams { Count = (uint)Math.Max(1, ((TxMsgTransferNonFungible_Multi)tx.msg).instanceIds?.Length ?? 1) };
                    return true;
                case TxTypes.TransferNonFungible_Multi_GasPayer:
                    kind = NativeFeeKind.TransferNonFungible;
                    parameters = new NativeFeeParams { Count = (uint)Math.Max(1, ((TxMsgTransferNonFungible_Multi_GasPayer)tx.msg).instanceIds?.Length ?? 1) };
                    return true;
                case TxTypes.MintFungible:
                    kind = NativeFeeKind.MintFungible;
                    parameters = new NativeFeeParams();
                    return true;
                case TxTypes.MintNonFungible:
                    kind = NativeFeeKind.MintNonFungible;
                    parameters = new NativeFeeParams();
                    return true;
                case TxTypes.BurnFungible:
                case TxTypes.BurnFungible_GasPayer:
                    kind = NativeFeeKind.BurnFungible;
                    parameters = new NativeFeeParams();
                    return true;
                case TxTypes.BurnNonFungible:
                case TxTypes.BurnNonFungible_GasPayer:
                    kind = NativeFeeKind.BurnNonFungible;
                    parameters = new NativeFeeParams();
                    return true;
                default:
                    kind = default;
                    parameters = null;
                    return false;
            }
        }

        /// <summary>
        /// Reads the gas ceiling a script declares through its AllowGas call: the node derives
        /// maxGas = price * limit from exactly that call while converting the transaction.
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
        public static NativeFeeParams ForScriptOperations(int operationCount, long freshRows)
        {
            var extraOperations = Math.Max(0, operationCount - 1);
            return new NativeFeeParams
            {
                FreshRows = freshRows,
                ScriptUnitsAllowance = 5000UL + 3000UL * (ulong)extraOperations
            };
        }

        /// <summary>
        /// Size of the signed envelope carried in the block, from the serialized message length.
        /// </summary>
        /// <remarks>
        /// Native transaction types append bare signatures, while Call/Call_Multi/Trade/Phantasma
        /// carry a length-prefixed witness array of address+signature pairs. This follows the
        /// transaction type rather than the fee kind because the two legitimately differ: burning
        /// several NFTs is priced with BurnNonFungible work units but travels as Call_Multi, and
        /// taking the witness form from the fee kind would undercount the envelope by 36 bytes.
        /// </remarks>
        private static uint EnvelopeBytesFor(TxTypes type, int serializedMessageLength)
        {
            switch (type)
            {
                case TxTypes.Call:
                case TxTypes.Call_Multi:
                case TxTypes.Trade:
                case TxTypes.Phantasma:
                    return (uint)serializedMessageLength + WitnessArrayLengthPrefixBytes + NativeFeeEstimator.WitnessArrayEntryBytes * WitnessCount;
                default:
                    return (uint)serializedMessageLength + NativeFeeEstimator.NativeSignatureBytes * WitnessCount;
            }
        }

        private Task<WalletGasConfigSnapshot> RequireGasConfigAsync()
        {
            return _gasConfig.GetAsync();
        }
    }
}
