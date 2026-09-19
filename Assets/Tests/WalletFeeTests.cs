using NUnit.Framework;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.VM;
using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace Phantasma.Tests
{
    /// <summary>
    /// Runs the fee code of the wallet, which is WalletGasConfigProvider and WalletFeeEstimator,
    /// against a fixed gas config of a chain on gas model v2. No network is involved.
    /// The estimator lives in Assembly-CSharp, and a test assembly cannot reference that one. The
    /// objects are therefore created and called through reflection, the same way
    /// CarbonDescriptionUtilsTests does it. The SDK types, such as TxMsg and GasConfig, are used
    /// directly.
    /// </summary>
    public class WalletFeeTests
    {
        // A gas config of a chain that runs gas model v2. Every test below checks the chain's
        // own formula applied to these numbers.
        private const ulong FeeMultiplier = 10000;
        private const ulong MinimumGasBill = 10_000_000;
        private const ulong DataEscrowPerRow = 200_000;
        private const uint UnitsPerByte = 25;

        private static GasConfigResult MakeGasConfig()
        {
            return new GasConfigResult
            {
                GasModelVersion = 2,
                BlockRateTarget = 1000,
                ExpiryWindow = 3_600_000,
                UnitsPerBlockDataByte = UnitsPerByte,
                GasConfig = new GasConfigDataResult
                {
                    Version = 1,
                    MaxNameLength = 255,
                    MaxTokenSymbolLength = 255,
                    FeeShift = 0,
                    MaxStructureSize = 1048576,
                    FeeMultiplier = FeeMultiplier.ToString(),
                    GasTokenId = "1",
                    DataTokenId = "2",
                    MinimumGasOffer = "10",
                    DataEscrowPerRow = DataEscrowPerRow.ToString(),
                    GasFeeTransfer = "10",
                    GasFeeQuery = "10",
                    GasFeeCreateTokenBase = "10000000000",
                    GasFeeCreateTokenSymbol = "10000000000",
                    GasFeeCreateTokenSeries = "2500000000",
                    GasFeePerByte = "250000",
                    GasFeeRegisterName = "10000000000000",
                    GasBurnRatioMul = "1",
                    GasBurnRatioShift = 0,
                    MinimumGasBill = MinimumGasBill.ToString(),
                    GasProducerRatioMul = "0",
                    GasProducerRatioShift = 0,
                    GasDappRatioMul = "0",
                    GasDappRatioShift = 0,
                    PolicyFeeCreateTokenBase = "100000000000000",
                    PolicyFeeCreateTokenSymbol = "100000000000000",
                    PolicyFeeCreateTokenSeries = "25000000000000",
                    PolicyFeeRegisterName = "100000000000000000",
                    LegacyDataEscrowPerRow = "2"
                }
            };
        }

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        private static Type ProviderType => FindType("Poltergeist.WalletGasConfigProvider");
        private static Type EstimatorType => FindType("Poltergeist.Wallet.WalletFeeEstimator");

        /// <summary>Provider over a canned fetch and a controllable clock; no network involved.</summary>
        private static object MakeProvider(Func<Task<GasConfigResult>> fetch, Func<DateTime> clock)
        {
            var ctor = ProviderType.GetConstructors().Single();
            return ctor.Invoke(new object[] { null, fetch, clock });
        }

        private static object MakeEstimator(object provider, string walletIdentifier,
            Func<string, Task<EstimateTransactionResult>> tier2, int offerMarginPercent = 0)
        {
            var ctor = EstimatorType.GetConstructors().Single();
            return ctor.Invoke(new object[]
            {
                provider, null, (Func<string>)(() => walletIdentifier), tier2, (Func<int>)(() => offerMarginPercent)
            });
        }

        private static object DefaultProvider()
        {
            return MakeProvider(() => Task.FromResult(MakeGasConfig()), () => DateTime.UtcNow);
        }

        // Stands in for Tier-2 in the tests that check the Tier-1 path. The estimator reads this
        // failure as "the service is not there" and keeps the Tier-1 numbers.
        private static Func<string, Task<EstimateTransactionResult>> NoTier2 =>
            _ => Task.FromException<EstimateTransactionResult>(new Exception("no tier-2 in this test"));

        /// <summary>Await + unwrap a Task&lt;WalletFeeEstimate&gt; obtained through reflection.</summary>
        private static object AwaitEstimate(object taskObject)
        {
            var task = (Task)taskObject;
            task.GetAwaiter().GetResult();
            return task.GetType().GetProperty("Result").GetValue(task);
        }

        private static T Prop<T>(object instance, string name)
        {
            return (T)instance.GetType().GetProperty(name).GetValue(instance);
        }

        private static object EstimateCarbon(object estimator, TxMsg tx, FeePlanOptions options = null)
        {
            var method = EstimatorType.GetMethod("EstimateCarbonAsync");
            return AwaitEstimate(method.Invoke(estimator, new object[] { tx, options }));
        }

        /// <summary>Returns the placeholder signatures the estimator builds for its Tier-2 dry-run.</summary>
        private static Witness[] DummyWitnesses(TxMsg tx)
        {
            var method = EstimatorType.GetMethod("DummyWitnessesFor", BindingFlags.NonPublic | BindingFlags.Static);
            return (Witness[])method.Invoke(null, new object[] { tx });
        }

        private static object EstimateScript(object estimator, byte[] script, byte[] payload, byte[] gasFrom,
            NativeFeeKind kind = NativeFeeKind.Script, NativeFeeParams p = null)
        {
            var method = EstimatorType.GetMethod("EstimateScriptAsync");
            return AwaitEstimate(method.Invoke(estimator, new object[] { "testnet", "main", script, payload, gasFrom, kind, p }));
        }

        private static Type RequirementType => FindType("Poltergeist.Wallet.WalletFeeRequirement");
        private static Type OrchestratorType => FindType("Poltergeist.Wallet.WalletTransactionOrchestrator");

        // KCAL has 10 decimals and SOUL has 8. The tests state them, so no token list has to be
        // loaded.
        private const uint KcalDecimals = 10;
        private const uint SoulDecimals = 8;
        private const int DisplayPrecision = 4;

        /// <summary>Runs the wallet's balance rule against balances the test states.</summary>
        private static string DescribeShortfall(object estimate, BigInteger availableFuel, BigInteger availableDeposit)
        {
            Func<string, uint> tokenDecimals = symbol =>
                symbol == DomainSettings.FuelTokenSymbol ? KcalDecimals : SoulDecimals;
            return (string)RequirementType.GetMethod("DescribeShortfall")
                .Invoke(null, new object[] { estimate, availableFuel, availableDeposit, tokenDecimals, DisplayPrecision });
        }

        /// <summary>Runs the text the confirmation shows for a transaction the dry-run rejected.</summary>
        private static string DescribeAbortWarning(object estimate)
        {
            return (string)OrchestratorType.GetMethod("DescribeAbortWarning")
                .Invoke(null, new object[] { estimate, KcalDecimals });
        }

        /// <summary>
        /// Returns a quote of a dapp transaction whose dry-run rejected it. The offer and the
        /// expected bill are deliberately far apart, so a text can be checked for which of the two
        /// it shows.
        /// </summary>
        private static object AbortedDappQuote(string reason, ulong maxGas, ulong maxData, ulong expectedBill)
        {
            var estimateType = FindType("Poltergeist.Wallet.WalletFeeEstimate");
            var quote = estimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { maxGas, maxData });
            quote = estimateType.GetMethod("WithExpectedBill").Invoke(quote, new object[] { expectedBill });
            return estimateType.GetMethod("WithAbort").Invoke(quote, new object[] { reason });
        }

        // The chain's own tokens, as the recorded config names them. Gas is token 1 and data is
        // token 2. Their storage rows are free. That is why the token id decides whether a
        // transfer has to put down a storage deposit.
        private const ulong GasTokenId = 1;
        private const ulong CustomTokenId = 7;

        private static TxMsg MakeTransfer(string payload, ulong tokenId = GasTokenId)
        {
            return new TxMsg
            {
                type = TxTypes.TransferFungible,
                gasFrom = Bytes32.Empty,
                payload = new SmallString(payload),
                msg = new TxMsgTransferFungible
                {
                    to = Bytes32.Empty,
                    tokenId = tokenId,
                    amount = 12345
                }
            };
        }

        // Returns a batch of calls the planner does not recognise. The transaction has the same
        // shape as the wallet's own multi burn. A Call_Multi message carries a list of signatures,
        // and nothing in the message says how long that list will be.
        private static TxMsg MakeCallMulti(int callCount)
        {
            var calls = new TxMsgCall[callCount];
            for (var i = 0; i < callCount; i++)
            {
                calls[i] = new TxMsgCall { moduleId = 999, methodId = 1, args = new byte[] { 1, 2, 3, 4 } };
            }

            return new TxMsg
            {
                type = TxTypes.Call_Multi,
                gasFrom = Bytes32.Empty,
                payload = new SmallString("PGLTEST"),
                msg = new TxMsgCall_Multi { calls = calls }
            };
        }

        // Every byte of the payload has to enter the bill at unitsPerByte times feeMultiplier
        // kcal-base. Under gas model v2 the whole transaction is billed, so two transfers that
        // differ only in the length of their payload have to differ by exactly that amount.
        // This runs the estimator's own measurement. It does not repeat the arithmetic here.
        [Test]
        public void CarbonEstimate_BillsEveryEnvelopeByte()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);

            var shortEstimate = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));
            var longEstimate = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4-plus-16-bytes"));

            var deltaBytes = (ulong)(Encoding.UTF8.GetByteCount("PGL2.0.4-plus-16-bytes") - Encoding.UTF8.GetByteCount("PGL2.0.4"));
            var expectedDelta = deltaBytes * UnitsPerByte * FeeMultiplier;

            var shortBill = Prop<ulong>(shortEstimate, "ExpectedGasBill");
            var longBill = Prop<ulong>(longEstimate, "ExpectedGasBill");
            Assert.Greater(shortBill, MinimumGasBill, "a real transfer bill must clear the minimum floor");
            Assert.AreEqual(expectedDelta, longBill - shortBill, "payload bytes must be billed at unitsPerByte * feeMultiplier");
        }

        // The chain's own token rows are free. A gas-token transfer therefore puts down no storage
        // deposit, and no assumption about the recipient can change its price. The estimate says
        // what will be settled. The wallet must not write "up to" in front of the transfer it
        // shows most often.
        [Test]
        public void CarbonEstimate_GasTokenTransferEscrowsNothingAndIsExact()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var estimate = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4", GasTokenId));

            Assert.AreEqual(0UL, Prop<ulong>(estimate, "MaxData"), "a gas-token row is free, so nothing is escrowed");
            Assert.IsTrue(Prop<bool>(estimate, "IsExact"), "nothing the plan assumed can move this bill");
        }

        // The balance row of any other token is paid for. The wallet does not look the recipient
        // up, so a transfer of such a token has to put down the deposit for one row. The number is
        // an upper bound. Stating that the recipient already holds the token removes both.
        [Test]
        public void CarbonEstimate_CustomTokenTransferCoversOneFreshRow()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);

            var assumed = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4", CustomTokenId));
            Assert.AreEqual(DataEscrowPerRow, Prop<ulong>(assumed, "MaxData"), "the recipient's balance row may be fresh");
            Assert.IsFalse(Prop<bool>(assumed, "IsExact"), "a plan that assumed a chain-state fact is a bound");

            var stated = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4", CustomTokenId),
                new FeePlanOptions { RecipientHoldsToken = true });
            Assert.AreEqual(0UL, Prop<ulong>(stated, "MaxData"), "a recipient that holds the token creates no row");
            Assert.IsTrue(Prop<bool>(stated, "IsExact"));
        }

        // Call_Multi is the shape the wallet's multi burn is sent in. Nothing in such a message says
        // how many signatures it will carry, and each one costs 96 bytes, so the planner refuses to
        // price it until it is told the number. The estimator states the wallet's single signature.
        // Without that the burn screen would show an exception instead of a price.
        [Test]
        public void CarbonEstimate_CallMultiIsPlannedForTheWalletsOwnWitness()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);

            var one = EstimateCarbon(estimator, MakeCallMulti(1));
            var three = EstimateCarbon(estimator, MakeCallMulti(3));

            Assert.GreaterOrEqual(Prop<ulong>(one, "MaxGas"), MinimumGasBill);
            Assert.Greater(Prop<ulong>(three, "ExpectedGasBill"), Prop<ulong>(one, "ExpectedGasBill"),
                "every call in the batch is priced, so three of them must cost more than one");
        }

        // The send path puts the wallet identifier in the payload when the caller passes none. An
        // estimate made with no payload therefore has to price those bytes. A difference here is
        // the kind of defect where the quote is short by exactly the size of the payload.
        [Test]
        public void ScriptEstimate_NullPayloadPricesTheWalletIdentifier()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST1", NoTier2);
            var script = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

            var nullPayload = EstimateScript(estimator, script, null, null);
            var explicitPayload = EstimateScript(estimator, script, Encoding.UTF8.GetBytes("PGLTEST1"), null);
            var longerPayload = EstimateScript(estimator, script, Encoding.UTF8.GetBytes("PGLTEST1-and-more"), null);

            Assert.AreEqual(Prop<ulong>(explicitPayload, "ExpectedGasBill"), Prop<ulong>(nullPayload, "ExpectedGasBill"),
                "null payload must be priced as the injected wallet identifier");
            Assert.Greater(Prop<ulong>(longerPayload, "ExpectedGasBill"), Prop<ulong>(nullPayload, "ExpectedGasBill"),
                "a longer payload must raise the bill");
        }

        // Serializing a TxMsg whose Bytes32 fields were only zeroed throws, because the byte
        // array inside such a field is null. Every VM-script transaction would then get no
        // estimate at all. The estimate has to finish without a gas payer and give a usable
        // ceiling.
        [Test]
        public void ScriptEstimate_SurvivesZeroInitializedStructDefaults()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var estimate = EstimateScript(estimator, new byte[] { 1, 2, 3 }, null, null);

            Assert.GreaterOrEqual(Prop<ulong>(estimate, "MaxGas"), MinimumGasBill);
            Assert.AreEqual(BigInteger.One, Prop<BigInteger>(estimate, "ScriptGasPrice"));
            Assert.AreEqual(new BigInteger(Prop<ulong>(estimate, "MaxGas")), Prop<BigInteger>(estimate, "ScriptGasLimit"),
                "the whole ceiling must land in the AllowGas limit argument");
        }

        // The ceiling of a script depends on the size of the script, so the builder has to run
        // twice. The first run uses the widest limit that can be written down, which is an upper
        // bound on the final size. The second run uses the real ceiling. A single run would measure
        // the transaction as too small whenever the real ceiling takes fewer bytes than the probe.
        // The last check is the one that matters for the money. The offer the wallet reports, and
        // checks the balance against, has to be the offer the script declares to the chain.
        // The second pass prices a script a few bytes shorter than the probe, so it arrives at a
        // lower ceiling. Reporting that lower number would let a transaction pass the wallet's
        // check and then be rejected by the node for an offer the sender cannot cover.
        [Test]
        public void BuildScriptWithGas_RunsSizingProbeThenFinalBuild()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);

            var calls = new System.Collections.Generic.List<(BigInteger price, BigInteger limit)>();
            Func<BigInteger, BigInteger, byte[]> buildScript = (price, limit) =>
            {
                calls.Add((price, limit));
                // Behaves like a real script, where the written gas limit adds its own bytes to
                // the size.
                return new byte[16 + limit.ToByteArray().Length];
            };

            var method = EstimatorType.GetMethod("BuildScriptWithGasAsync");
            var task = (Task)method.Invoke(estimator, new object[]
            {
                "testnet", "main", null, null, buildScript, NativeFeeKind.Script, null
            });
            task.GetAwaiter().GetResult();
            var result = task.GetType().GetProperty("Result").GetValue(task);
            var script = (byte[])result.GetType().GetField("Item1").GetValue(result);
            var estimate = result.GetType().GetField("Item2").GetValue(result);

            Assert.AreEqual(2, calls.Count, "the script must be built exactly twice: sizing probe + final");
            Assert.AreEqual(BigInteger.One, calls[0].price);
            Assert.AreEqual(new BigInteger(long.MaxValue), calls[0].limit, "the probe must use the widest encodable limit");
            Assert.AreEqual(BigInteger.One, calls[1].price);
            Assert.AreEqual(Prop<BigInteger>(estimate, "ScriptGasLimit"), calls[1].limit,
                "the reported offer must be the ceiling the returned script declares");
            Assert.LessOrEqual(script.Length, 16 + new BigInteger(long.MaxValue).ToByteArray().Length,
                "the final script must never be larger than the probe the estimate was taken on");
        }

        // Tier-2 sharpens what the user sees, which is the exact bill and the real deposit. It must
        // never move the ceilings. Those stay the Tier-1 offer, and the part that is not used is
        // returned.
        [Test]
        public void Tier2_RefinesExpectedNumbersButNotCeilings()
        {
            var tier2 = new Func<string, Task<EstimateTransactionResult>>(_ => Task.FromResult(new EstimateTransactionResult
            {
                WouldAbort = false,
                GasBillKcalBase = "44600000",
                DataRows = "1",
                DataEscrowAtoms = "200000",
                DataRefundAtoms = "0",
                RecommendedMaxGas = "51290000",
                RecommendedMaxData = "230000"
            }));

            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", tier2);
            var tier1Only = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2),
                MakeTransfer("PGL2.0.4"));
            var refined = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));

            Assert.IsTrue(Prop<bool>(refined, "IsExact"));
            Assert.AreEqual(44_600_000UL, Prop<ulong>(refined, "ExpectedGasBill"), "the displayed bill must be the dry-run's exact bill");
            Assert.AreEqual(200_000UL, Prop<ulong>(refined, "ExpectedEscrowAtoms"));
            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxGas"), Prop<ulong>(refined, "MaxGas"), "Tier-2 must not move the gas ceiling");
            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxData"), Prop<ulong>(refined, "MaxData"), "Tier-2 must not move the escrow ceiling");
        }

        // A verdict that the transaction would abort is a result and not an exception. The wallet's
        // own drafts stop and show the reason. A dapp prompt only warns. Throwing here would force
        // both of them down the same path.
        [Test]
        public void Tier2_AbortIsSurfacedNotThrown()
        {
            var tier2 = new Func<string, Task<EstimateTransactionResult>>(_ => Task.FromResult(new EstimateTransactionResult
            {
                WouldAbort = true,
                AbortReason = "Constraint failed: balance too low"
            }));

            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", tier2);
            var estimate = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));

            StringAssert.Contains("balance too low", Prop<string>(estimate, "AbortReason"));
            Assert.IsFalse(Prop<bool>(estimate, "IsExact"));
            Assert.GreaterOrEqual(Prop<ulong>(estimate, "MaxGas"), MinimumGasBill, "Tier-1 ceilings must survive an abort verdict");
        }

        // A node that does not serve the estimate service must not cost one useless request per
        // quote. One failure mutes the attempt for the retry interval, and the mute ends when that
        // interval has passed.
        [Test]
        public void Tier2_FailureMutesFurtherProbes()
        {
            var now = new DateTime(2026, 07, 29, 12, 0, 0, DateTimeKind.Utc);
            var provider = MakeProvider(() => Task.FromResult(MakeGasConfig()), () => now);

            var tier2Calls = 0;
            var tier2 = new Func<string, Task<EstimateTransactionResult>>(_ =>
            {
                tier2Calls++;
                return Task.FromException<EstimateTransactionResult>(new Exception("503 estimate service unavailable"));
            });

            var estimator = MakeEstimator(provider, "PGLTEST", tier2);
            EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));
            EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));
            Assert.AreEqual(1, tier2Calls, "the second quote must not re-probe a muted estimate service");

            now = now.AddMinutes(6); // past the 5-minute mute
            EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));
            Assert.AreEqual(2, tier2Calls, "the probe must resume after the mute elapses");
        }

        // The provider has to fetch once and then serve the cached snapshot until it expires. After
        // a refresh that failed it has to keep serving the last good snapshot. Otherwise one failed
        // call to the endpoint would fail every estimate.
        [Test]
        public void Provider_CachesRefreshesAndStaleServes()
        {
            var now = new DateTime(2026, 07, 29, 12, 0, 0, DateTimeKind.Utc);
            var fetches = 0;
            var failNext = false;
            var fetch = new Func<Task<GasConfigResult>>(() =>
            {
                fetches++;
                return failNext
                    ? Task.FromException<GasConfigResult>(new Exception("endpoint hiccup"))
                    : Task.FromResult(MakeGasConfig());
            });

            var provider = MakeProvider(fetch, () => now);
            var get = ProviderType.GetMethod("GetAsync");

            object Snapshot()
            {
                var task = (Task)get.Invoke(provider, null);
                task.GetAwaiter().GetResult();
                return task.GetType().GetProperty("Result").GetValue(task);
            }

            var first = Snapshot();
            now = now.AddMinutes(5);
            Assert.AreSame(first, Snapshot(), "within the TTL the same snapshot must be served without a fetch");
            Assert.AreEqual(1, fetches);

            now = now.AddMinutes(6); // past the 10-minute TTL
            failNext = true;
            var stale = Snapshot();
            Assert.AreSame(first, stale, "a failed refresh must serve the last good snapshot");
            Assert.AreEqual(2, fetches);

            now = now.AddSeconds(30);
            Snapshot();
            Assert.AreEqual(2, fetches, "failed refreshes must not be retried more often than the retry interval");

            now = now.AddMinutes(1);
            failNext = false;
            var refreshed = Snapshot();
            Assert.AreEqual(3, fetches, "the refresh must be retried once the retry interval elapses");
            Assert.AreNotSame(first, refreshed);
        }

        // Invalidate is what runs when the endpoint or the nexus changes. Nothing may survive it,
        // and that includes the last good snapshot. A snapshot from another chain is wrong, and
        // being recent would not help.
        [Test]
        public void Provider_InvalidateDropsTheStaleFallback()
        {
            var now = new DateTime(2026, 07, 29, 12, 0, 0, DateTimeKind.Utc);
            var fail = false;
            var provider = MakeProvider(
                () => fail
                    ? Task.FromException<GasConfigResult>(new Exception("other endpoint is down"))
                    : Task.FromResult(MakeGasConfig()),
                () => now);
            var get = ProviderType.GetMethod("GetAsync");

            ((Task)get.Invoke(provider, null)).GetAwaiter().GetResult();

            ProviderType.GetMethod("Invalidate").Invoke(provider, null);
            fail = true;
            var task = (Task)get.Invoke(provider, null);
            var ex = Assert.Throws<AggregateException>(() => task.Wait());
            StringAssert.Contains("other endpoint is down", ex.InnerException.Message);
        }

        // The Tier-2 dry-run is sent as a serialized transaction, and the bill depends on its size.
        // That transaction must be exactly as large as the one the plan was priced for. Two
        // different pieces of code produce the two sizes. The estimator fills the signature slots
        // itself, and the planner asks the SDK for the size. This test compares them, for both
        // ways a transaction can carry signatures: a plain one with a single signature, and the
        // Call_Multi the multi burn is sent in.
        [Test]
        public void DummySignedEnvelope_MatchesTheSizeThePlannerPriced()
        {
            foreach (var message in new[] { MakeTransfer("PGL2.0.4"), MakeCallMulti(2) })
            {
                var tx = message;
                tx.expiry = 1; // fixed-width, value irrelevant
                var signed = new SignedTxMsg { msg = tx, witnesses = DummyWitnesses(tx) };

                Assert.AreEqual(
                    SignedTxMsg.EnvelopeBytes(tx, signed.witnesses.Length),
                    CarbonBlob.Serialize(signed).Length,
                    $"the dry-run envelope of a {tx.type} must be the size the plan was priced for");
            }
        }


        // The node's dry-run runs the transaction against the chain as it is now, and that answer
        // can be wrong by the time the transaction is included. A wrong "would abort" used to stop
        // the send with no way past it, which left the user unable to move funds at all. The
        // verdict is a warning now. The balance rule must not read it, and the text the user
        // confirms must carry the reason and the price of going on.
        [Test]
        public void AbortVerdict_IsAWarningAndNotARefusal()
        {
            // 5,000,000,000 kcal-base is 0.5 KCAL at 10 decimals, and 1,000,000 is 0.0001 KCAL.
            var quote = AbortedDappQuote("Constraint failed: balance too low", 5_000_000_000, 200_000, 1_000_000);

            Assert.IsNull(DescribeShortfall(quote, availableFuel: 5_000_000_000, availableDeposit: 200_000),
                "a transaction the balances cover must not be refused over a dry-run verdict");

            var warning = DescribeAbortWarning(quote);
            StringAssert.Contains("balance too low", warning, "the user has to see the reason the node gave");
            StringAssert.Contains("0.5", warning, "the offer is the most such a transaction can cost, so the offer is the number shown");
            StringAssert.Contains(DomainSettings.FuelTokenSymbol, warning);
            StringAssert.DoesNotContain("0.0001", warning, "the expected bill is not what an aborted transaction costs");
            StringAssert.Contains("storage deposit", warning, "a transaction that escrows something gets its deposit back");
        }

        // The balance rule is the one hard refusal left. It has to run whatever the dry-run said,
        // because an offer the wallet cannot cover is rejected by the node itself.
        [Test]
        public void AbortVerdict_DoesNotReplaceTheBalanceCheck()
        {
            var quote = AbortedDappQuote("Constraint failed: balance too low", 5_000_000_000, 200_000, 1_000_000);

            var shortfall = DescribeShortfall(quote, availableFuel: 4_999_999_999, availableDeposit: 200_000);

            StringAssert.Contains(DomainSettings.FuelTokenSymbol, shortfall);
            StringAssert.DoesNotContain("balance too low", shortfall,
                "the dry-run verdict must not take the place of the message about the missing fuel");
        }

        // A transaction that is covered and was not rejected produces no warning at all.
        [Test]
        public void AbortWarning_IsAbsentWithoutAVerdict()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var estimate = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));

            Assert.IsNull(DescribeAbortWarning(estimate));
        }

        // The payload field of a transaction holds 255 bytes. A node running the current rules
        // rejects a longer one, and an older node cuts it, which mines something the user never
        // signed. Pricing a cut payload hid both cases. The wallet refuses instead.
        [Test]
        public void ScriptEstimate_RefusesAPayloadTheTransactionCannotCarry()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var script = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var tooLong = new byte[256];

            var ownDraft = Assert.Throws<ArgumentException>(() => EstimateScript(estimator, script, tooLong, null));
            StringAssert.Contains("256", ownDraft.Message, "the message has to name the size that was offered");
            StringAssert.Contains("255", ownDraft.Message, "the message has to name the limit");

            var dappQuote = Assert.Throws<ArgumentException>(() =>
            {
                var method = EstimatorType.GetMethod("EstimateDappScriptAsync");
                AwaitEstimate(method.Invoke(estimator, new object[] { "testnet", "main", script, tooLong, null }));
            });
            StringAssert.Contains("255", dappQuote.Message, "a dapp transaction is refused the same way");
        }

        // The limit is 255 bytes and every one of them is billed. A payload of exactly 255 bytes
        // is priced, and it costs one byte more than a payload of 254.
        [Test]
        public void ScriptEstimate_PricesEveryByteOfTheLargestPayload()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var script = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

            var largest = EstimateScript(estimator, script, new byte[255], null);
            var oneByteShorter = EstimateScript(estimator, script, new byte[254], null);

            Assert.AreEqual(UnitsPerByte * FeeMultiplier,
                Prop<ulong>(largest, "ExpectedGasBill") - Prop<ulong>(oneByteShorter, "ExpectedGasBill"),
                "the last byte the field holds must be billed like every other one");
        }


        // The node builds a script transaction from the script and reads the gas ceiling out of its
        // AllowGas call. The dry-run envelope therefore has to declare that same ceiling. It used
        // to declare the ceiling measured on the final script, which is a few bytes shorter than
        // the sizing probe and so prices lower. The node answered "gas mismatch" to every script
        // transaction the wallet built, and the wallet read that as a transaction that fails
        // on-chain.
        [Test]
        public void ScriptEstimate_DryRunDeclaresTheCeilingTheScriptDeclares()
        {
            string captured = null;
            var tier2 = new Func<string, Task<EstimateTransactionResult>>(txData =>
            {
                captured = txData;
                return Task.FromResult(new EstimateTransactionResult
                {
                    WouldAbort = false,
                    GasBillKcalBase = "12345678",
                    DataRows = "0",
                    DataEscrowAtoms = "0",
                    DataRefundAtoms = "0"
                });
            });

            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", tier2);
            var payer = PhantasmaKeys.Generate();

            var method = EstimatorType.GetMethod("BuildScriptWithGasAsync");
            Func<BigInteger, BigInteger, byte[]> buildScript = (price, limit) =>
            {
                var sb = new ScriptBuilder();
                sb.AllowGas(payer.Address, Address.Null, price, limit);
                sb.TransferTokens("KCAL", payer.Address, Address.Null, 1000);
                sb.SpendGas(payer.Address);
                return sb.EndScript();
            };

            var task = (Task)method.Invoke(estimator, new object[]
            {
                "testnet", "main", null, payer.Address.GetPublicKey(), buildScript, NativeFeeKind.Script, null
            });
            task.GetAwaiter().GetResult();
            var result = task.GetType().GetProperty("Result").GetValue(task);
            var estimate = result.GetType().GetField("Item2").GetValue(result);

            Assert.IsNotNull(captured, "the dry-run has to be attempted for this test to mean anything");
            var envelope = CarbonBlob.New<SignedTxMsg>(Base16.Decode(captured));
            Assert.AreEqual(Prop<ulong>(estimate, "MaxGas"), envelope.msg.maxGas,
                "the envelope sent to the dry-run must offer what the script itself declares");
        }


        // A transaction a dapp built is asked about like any other one. The prompt that allows the
        // dapp runs before the transaction is priced, so nothing there was an answer about the
        // verdict, and the send panel that follows accepts the Enter key as Send. An exemption for
        // a dapp draft therefore let a stray keystroke pay the whole offer of a transaction the
        // chain is expected to reject. The draft below is built the way the Link paths build one.
        [Test]
        public void AbortVerdict_ADappTransactionIsAskedAboutToo()
        {
            var quote = AbortedDappQuote("Constraint failed: balance too low", 5_000_000_000, 200_000, 1_000_000);
            var draftType = FindType("Poltergeist.Wallet.WalletTransactionDraft");
            var forCarbon = draftType.GetMethod("ForCarbon");
            var draft = forCarbon.Invoke(null, new object[] { "burn", new TxMsg(), "main", quote, null });

            var needsQuestion = OrchestratorType.GetMethod("NeedsSendAnywayConfirmation");
            var phantasma = Enum.Parse(FindType("Poltergeist.PlatformKind"), "Phantasma");

            Assert.IsTrue((bool)needsQuestion.Invoke(null, new[] { draft, phantasma }),
                "a dapp draft with a verdict has to be asked about, like the wallet's own");

            var quiet = forCarbon.Invoke(null, new object[] { "burn", new TxMsg(), "main", QuoteWithoutAVerdict(), null });
            Assert.IsFalse((bool)needsQuestion.Invoke(null, new[] { quiet, phantasma }),
                "a draft the dry run did not reject must not raise a question");
        }

        /// <summary>Returns a dapp quote the dry-run accepted.</summary>
        private static object QuoteWithoutAVerdict()
        {
            var estimateType = FindType("Poltergeist.Wallet.WalletFeeEstimate");
            return estimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { 5_000_000_000UL, 200_000UL });
        }

        // The Link path that carries a prebuilt transaction signs it, and sometimes sends it. Both
        // are refused when the payload does not fit the field, before the user is asked anything.
        // The quote path of that flow swallows a pricing failure and shows "Fee: unknown", so
        // without this check the transaction went on to the node.
        [Test]
        public void PrebuiltTransaction_WithAnOversizedPayloadIsRefusedBeforeThePrompt()
        {
            var connectorType = FindType("Poltergeist.WalletConnector");
            var describe = connectorType.GetMethod("DescribeUnusablePrebuiltTransaction",
                BindingFlags.NonPublic | BindingFlags.Static);

            var script = new byte[] { 1, 2, 3, 4 };
            var expiry = DateTime.UtcNow.AddMinutes(20);

            var tooLong = new Transaction("simnet", "main", script, expiry, new byte[256]);
            var refusal = (string)describe.Invoke(null, new object[] { tooLong, "simnet" });
            StringAssert.Contains("256", refusal, "the message has to name the size that was offered");
            StringAssert.Contains("255", refusal, "the message has to name the limit");

            var largest = new Transaction("simnet", "main", script, expiry, new byte[255]);
            Assert.IsNull(describe.Invoke(null, new object[] { largest, "simnet" }),
                "a payload of exactly 255 bytes fits and must not be refused");

            var otherNexus = new Transaction("mainnet", "main", script, expiry, new byte[8]);
            StringAssert.Contains("nexus mismatch", (string)describe.Invoke(null, new object[] { otherNexus, "simnet" }),
                "the wallet only works on its own nexus");
        }


        // The margin is the one number a sender of this chain controls, and it buys nothing but
        // room for the wallet's own estimate to be wrong on the low side. It therefore moves the
        // offer and must never move the bill the user is shown, which is what the chain settles.
        [Test]
        public void OfferMargin_RaisesTheOfferAndLeavesTheBillAlone()
        {
            var plain = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("PGL2.0.4", CustomTokenId));
            var withMargin = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2, offerMarginPercent: 10),
                MakeTransfer("PGL2.0.4", CustomTokenId));

            Assert.AreEqual(Prop<ulong>(plain, "MaxGas") * 110 / 100, Prop<ulong>(withMargin, "MaxGas"),
                "the gas ceiling carries the margin");
            Assert.AreEqual(Prop<ulong>(plain, "MaxData") * 110 / 100, Prop<ulong>(withMargin, "MaxData"),
                "the storage ceiling carries it too, because the chain aborts on storage as well");
            Assert.AreEqual(Prop<ulong>(plain, "ExpectedGasBill"), Prop<ulong>(withMargin, "ExpectedGasBill"),
                "the bill is what the chain settles, and a larger offer does not change it");
        }

        // A script declares its ceiling inside itself, so the margin has to be in the number the
        // final script is built with. Applying it after the build would offer one number and
        // declare another, which is the mismatch the node refuses.
        [Test]
        public void OfferMargin_IsInsideTheCeilingTheScriptDeclares()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2, offerMarginPercent: 25);

            var calls = new System.Collections.Generic.List<BigInteger>();
            Func<BigInteger, BigInteger, byte[]> buildScript = (price, limit) =>
            {
                calls.Add(limit);
                return new byte[16 + limit.ToByteArray().Length];
            };

            var method = EstimatorType.GetMethod("BuildScriptWithGasAsync");
            var task = (Task)method.Invoke(estimator, new object[]
            {
                "testnet", "main", null, null, buildScript, NativeFeeKind.Script, null
            });
            task.GetAwaiter().GetResult();
            var result = task.GetType().GetProperty("Result").GetValue(task);
            var estimate = result.GetType().GetField("Item2").GetValue(result);

            var plain = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var plainTask = (Task)method.Invoke(plain, new object[]
            {
                "testnet", "main", null, null, buildScript, NativeFeeKind.Script, null
            });
            plainTask.GetAwaiter().GetResult();
            var plainEstimate = plainTask.GetType().GetProperty("Result").GetValue(plainTask).GetType()
                .GetField("Item2").GetValue(plainTask.GetType().GetProperty("Result").GetValue(plainTask));

            Assert.AreEqual(calls[1], Prop<BigInteger>(estimate, "ScriptGasLimit"),
                "the script must be built with the ceiling the estimate reports");
            Assert.Greater(Prop<ulong>(estimate, "MaxGas"), Prop<ulong>(plainEstimate, "MaxGas"),
                "the margin has to reach the ceiling of a script as well");
        }

    }
}
