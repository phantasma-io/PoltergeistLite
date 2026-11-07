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
    /// Asks the node to dry-run a transaction before it is signed, and holds what the fee
    /// estimators of the wallet share: the chain's gas config, the envelope of a dry run, and the
    /// rules for the payload.
    /// </summary>
    /// <remarks>
    /// When the node serves the Tier-2 estimate service, the envelope just built is dry-run against
    /// the chain as it is now. That sharpens the numbers shown to the user, and it catches a
    /// transaction that would abort before anything is signed. The envelope carries placeholder
    /// signatures and is never signed or sent.
    /// The estimators that use it: <see cref="WalletCarbonFeeEstimator"/> for the Carbon
    /// transactions the wallet builds, <see cref="WalletScriptFeeEstimator"/> for its scripts, and
    /// <see cref="WalletDappFeeEstimator"/> for transactions a dapp built.
    /// </remarks>
    public sealed class WalletFeeDryRun
    {
        // The wallet signs every transaction it builds with exactly one key. The account that
        // sends always pays the gas itself, so the wallet never builds a transaction that needs a
        // second signature from a separate gas payer.
        internal const int WitnessCount = 1;

        // The largest payload a transaction can carry. A node running the current rules rejects a
        // script transaction whose payload is longer. An older node cuts it to this size instead,
        // and then mines something the sender never signed. The wallet refuses such a payload, so
        // it behaves the same way against both nodes.
        private const int MaxPayloadBytes = 255;

        // The lifetime given to the copy used for the dry-run. The node does not check an expiry of
        // zero, so the copy would pass without one. It carries a lifetime all the same, because the
        // transaction that is sent carries one. The node refuses an expiry beyond the expiry window
        // of the chain, so the lifetime is cut down to that window if the window is shorter.
        // The real transaction gets its expiry when it is signed, not here.
        private static readonly TimeSpan EstimateExpiry = TimeSpan.FromMinutes(5);

        // The text the RPC puts in its error when the node cut a dry run off at its work budget.
        // The RPC answers that case with HTTP 400 and this sentence, and a missing service with
        // HTTP 503 and another one. The SDK hands both over inside one message string, so the
        // sentence is what tells a script the node cannot price from a service that is not there.
        private const string TooHeavyToEstimateText = "Transaction too heavy to estimate";

        // How many times a dry run that got no answer is sent in all, see TryDryRunAsync.
        private const int DryRunAttempts = 2;

        // The provider object lives as long as the AccountManager. A change of endpoint clears
        // what it holds and does not replace the object. The API is looked up on every call,
        // because UpdateAPIs replaces that object.
        private readonly WalletGasConfigProvider _gasConfig;
        private readonly Func<PhantasmaAPI> _apiProvider;
        private readonly Func<string> _walletIdentifier;

        // A hook for the tests. EditMode tests put a prepared answer here in place of the real
        // Tier-2 request. They can then run the refine and abort paths without a network.
        private readonly Func<string, Task<EstimateTransactionResult>> _estimateTransactionOverride;

        public WalletFeeDryRun(WalletGasConfigProvider gasConfig,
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

        // The node client of the moment. Null while no endpoint is set up, and in tests that only
        // check the offline paths.
        internal PhantasmaAPI Api => _apiProvider?.Invoke();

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
        internal static FeePlanOptions PlanOptionsFor(in TxMsg tx, FeePlanOptions options)
        {
            var planned = options?.Clone() ?? new FeePlanOptions();
            if (!planned.WitnessCount.HasValue && SignedTxMsg.RequiredWitnesses(tx) == null)
            {
                planned.WitnessCount = WitnessCount;
            }

            return planned;
        }

        internal Task<WalletGasConfigSnapshot> RequireGasConfigAsync()
        {
            return _gasConfig.GetAsync();
        }
        /// <summary>
        /// Asks the node to dry-run the transaction and puts its exact numbers into the Tier-1
        /// estimate. Any failure leaves the Tier-1 numbers as they are. Tier-2 only sharpens them,
        /// and a node without a query plane is not meant to serve it at all.
        /// </summary>
        internal async Task<WalletFeeEstimate> RefineWithTier2Async(WalletFeeEstimate tier1, TxMsg probe, WalletGasConfigSnapshot snapshot)
        {
            var (result, tooHeavy) = await TryDryRunAsync(probe, snapshot);
            if (tooHeavy && IsScript(probe))
            {
                // The node did not run the script, so there is no verdict and no bill. The chain
                // itself may still accept the transaction. The confirmation warns, and the user
                // decides.
                return tier1.WithCannotEstimate();
            }

            // A Carbon message the node refused as too heavy is handled like a missing answer. Its
            // ceilings come from the chain's own formula or from its sender, and they do not depend
            // on the dry run, so the refusal leaves nothing to warn about.
            if (result == null)
            {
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

        /// <summary>
        /// Sends a dry run of the transaction to the node. Returns the node's answer, or null when
        /// the service is not there or the request failed. <c>TooHeavy</c> is true when the node
        /// refused to run the transaction, because it is above the node's work budget.
        /// </summary>
        internal async Task<(EstimateTransactionResult Answer, bool TooHeavy)> TryDryRunAsync(TxMsg probe, WalletGasConfigSnapshot snapshot)
        {
            // A chain older than gas model v2 answers this endpoint with an error by design, so
            // the request is skipped. It does not change how a fee is computed.
            if (snapshot.GasModelVersion < 2)
            {
                return (null, false);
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
                return (null, false);
            }

            // A request that got no answer, such as a timeout, a lost connection or an HTTP 503, is
            // sent once more. A refusal as too heavy is not sent again: the node refuses the same
            // transaction the same way, and a repeat would double the requests of every refused NFT
            // group. The SDK would repeat every failure, so it is asked to try once.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return (await EstimateTransactionAsync(txData), false);
                }
                catch (Exception ex)
                {
                    if (ex.Message.Contains(TooHeavyToEstimateText))
                    {
                        Log.Write($"The node refused to dry-run this transaction, it is above the node's work budget: {ex.Message}");
                        return (null, true);
                    }

                    if (attempt < DryRunAttempts)
                    {
                        Log.Write($"Tier-2 estimate got no answer, asking once more: {ex.Message}");
                        continue;
                    }

                    // The failure belongs to this request alone. The next dry run asks the node
                    // again. A node without the service then costs two failed requests per quote,
                    // and a failure that passes by itself never leaves the transactions that follow
                    // unchecked.
                    Log.Write($"Tier-2 estimate unavailable, using Tier-1 numbers: {ex.Message}");
                    return (null, false);
                }
            }
        }

        // Returns true for the envelope of a VM script. The node converts a script transaction into
        // a Carbon envelope of one of these two types. Every other type is a Carbon message.
        private static bool IsScript(in TxMsg tx)
        {
            return tx.type == TxTypes.Phantasma || tx.type == TxTypes.Phantasma_Raw;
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

            // One attempt. TryDryRunAsync decides whether a failure is worth a second one.
            return AsyncPhantasma.FromApi<EstimateTransactionResult>(
                (onSuccess, onError) => api.EstimateTransaction(
                    txData,
                    onSuccess,
                    onError,
                    timeout: NetworkRetryPolicy.BlockingRequestTimeoutSeconds,
                    retries: 0),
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

        internal static TxMsg BuildConvertedScriptTx(string nexus, string chain, byte[] script, byte[] gasFromPublicKey)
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
        internal byte[] ResolvePayload(byte[] payload)
        {
            return payload ?? Encoding.UTF8.GetBytes(_walletIdentifier() ?? string.Empty);
        }

        // The copy used for the dry-run needs the payload as a SmallString. Bytes that are not
        // valid UTF-8 can change length on the way through it. The size measured above avoids that
        // on purpose, by counting the raw bytes. For the wallet's own identifier, which is plain
        // ASCII, the conversion is exact. For an unusual dapp payload it can be off by a few bytes,
        // and only on a number shown to the user, never on a ceiling.
        // The payload was checked against the field size before this point, so nothing is cut here.
        internal static SmallString PayloadForWire(byte[] payloadBytes)
        {
            if (payloadBytes.Length == 0)
            {
                return SmallString.Empty;
            }

            return SmallString.FromBytes(payloadBytes, 0, payloadBytes.Length);
        }

        // Refuses a payload the transaction cannot carry. The message names no argument, because
        // the draft builders show it to the user.
        internal static void RequirePayloadFits(byte[] payloadBytes)
        {
            var tooLong = DescribeOversizedPayload(payloadBytes);
            if (tooLong != null)
            {
                throw new ArgumentException(tooLong);
            }
        }

        internal static long EstimateExpiryMs(WalletGasConfigSnapshot snapshot)
        {
            var lifetime = EstimateExpiry <= snapshot.ExpiryWindow ? EstimateExpiry : snapshot.ExpiryWindow;
            return DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeMilliseconds();
        }

        internal static ulong ParseU64OrZero(string value)
        {
            return ulong.TryParse(value, out var parsed) ? parsed : 0;
        }

        /// <summary>
        /// Reads the gas ceiling a script declares in its AllowGas call. While the node converts
        /// the transaction, it takes maxGas from that same call, as price times limit.
        /// </summary>
        internal static bool TryReadScriptGasCeiling(byte[] script, out ulong maxGas)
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
    }
}
