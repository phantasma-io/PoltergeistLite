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
    /// Runs the fee code of the wallet, which is WalletGasConfigProvider, WalletFeeDryRun and the
    /// three estimators built on it, against a fixed gas config of a chain on gas model v2. No
    /// network is involved.
    /// The estimators live in Assembly-CSharp, and a test assembly cannot reference that one. The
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

        private static Type ProviderType => LoadedTypes.Find("Poltergeist.WalletGasConfigProvider");
        private static Type DryRunType => LoadedTypes.Find("Poltergeist.Wallet.WalletFeeDryRun");
        private static Type CarbonEstimatorType => LoadedTypes.Find("Poltergeist.Wallet.WalletCarbonFeeEstimator");
        private static Type ScriptEstimatorType => LoadedTypes.Find("Poltergeist.Wallet.WalletScriptFeeEstimator");
        private static Type DappEstimatorType => LoadedTypes.Find("Poltergeist.Wallet.WalletDappFeeEstimator");

        /// <summary>Provider over a canned fetch and a controllable clock; no network involved.</summary>
        private static object MakeProvider(Func<Task<GasConfigResult>> fetch, Func<DateTime> clock)
        {
            var ctor = ProviderType.GetConstructors().Single();
            return ctor.Invoke(new object[] { null, fetch, clock });
        }

        /// <summary>The three fee estimators of the wallet over one shared dry run.</summary>
        private sealed class Estimators
        {
            public object Carbon;
            public object Script;
            public object Dapp;
        }

        /// <summary>Builds the fee estimators the way AccountManager builds them.</summary>
        private static Estimators MakeEstimator(object provider, string walletIdentifier,
            Func<string, Task<EstimateTransactionResult>> tier2, int offerMarginPercent = 0, BigInteger? availableFuel = null)
        {
            var dryRun = DryRunType.GetConstructors().Single()
                .Invoke(new object[] { provider, null, (Func<string>)(() => walletIdentifier), tier2 });
            Func<int> margin = () => offerMarginPercent;
            // Without a balance the estimator asks the node nothing about a script's ceiling.
            var fuel = availableFuel.HasValue ? (Func<BigInteger>)(() => availableFuel.Value) : null;
            return new Estimators
            {
                Carbon = CarbonEstimatorType.GetConstructors().Single().Invoke(new object[] { dryRun, margin }),
                Script = ScriptEstimatorType.GetConstructors().Single().Invoke(new object[] { dryRun, margin, fuel }),
                Dapp = DappEstimatorType.GetConstructors().Single().Invoke(new object[] { dryRun })
            };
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

        /// <summary>Returns the name of the warning an estimate carries, such as "None".</summary>
        private static string WarningOf(object estimate)
        {
            return Prop<object>(estimate, "Warning").ToString();
        }

        /// <summary>Adds up estimates the way a draft split into several transactions does.</summary>
        private static object AddUp(params object[] parts)
        {
            var estimateType = LoadedTypes.Find("Poltergeist.Wallet.WalletFeeEstimate");
            var list = (System.Collections.IList)Activator.CreateInstance(
                typeof(System.Collections.Generic.List<>).MakeGenericType(estimateType));
            foreach (var part in parts)
            {
                list.Add(part);
            }

            return estimateType.GetMethod("Aggregate").Invoke(null, new object[] { list });
        }

        private static object EstimateCarbon(Estimators estimator, TxMsg tx, FeePlanOptions options = null)
        {
            var method = CarbonEstimatorType.GetMethod("EstimateCarbonAsync");
            return AwaitEstimate(method.Invoke(estimator.Carbon, new object[] { tx, options }));
        }

        /// <summary>Quotes a Carbon transaction a dapp built, the way the Link path does.</summary>
        private static object EstimateDappCarbon(Estimators estimator, TxMsg tx)
        {
            var method = DappEstimatorType.GetMethod("EstimateDappCarbonAsync");
            return AwaitEstimate(method.Invoke(estimator.Dapp, new object[] { tx }));
        }

        /// <summary>Returns the placeholder signatures the estimator builds for its Tier-2 dry-run.</summary>
        private static Witness[] DummyWitnesses(TxMsg tx)
        {
            var method = DryRunType.GetMethod("DummyWitnessesFor", BindingFlags.NonPublic | BindingFlags.Static);
            return (Witness[])method.Invoke(null, new object[] { tx });
        }

        private static object EstimateScript(Estimators estimator, byte[] script, byte[] payload, byte[] gasFrom,
            NativeFeeKind kind = NativeFeeKind.Script, NativeFeeParams p = null)
        {
            var method = ScriptEstimatorType.GetMethod("EstimateScriptAsync");
            return AwaitEstimate(method.Invoke(estimator.Script, new object[] { "testnet", "main", script, payload, gasFrom, kind, p }));
        }

        private static Type RequirementType => LoadedTypes.Find("Poltergeist.Wallet.WalletFeeRequirement");
        private static Type OrchestratorType => LoadedTypes.Find("Poltergeist.Wallet.WalletTransactionOrchestrator");

        // KCAL has 10 decimals and SOUL has 8. The tests state them, so no token list has to be
        // loaded.
        private const uint KcalDecimals = 10;
        private const uint SoulDecimals = 8;
        private const int DisplayPrecision = 4;

        /// <summary>Runs the wallet's balance rule against balances the test states.</summary>
        private static string DescribeShortfall(object estimate, BigInteger availableFuel, BigInteger availableDeposit, BigInteger fuelMoved = default)
        {
            Func<string, uint> tokenDecimals = symbol =>
                symbol == DomainSettings.FuelTokenSymbol ? KcalDecimals : SoulDecimals;
            return (string)RequirementType.GetMethod("DescribeShortfall")
                .Invoke(null, new object[] { estimate, availableFuel, availableDeposit, tokenDecimals, DisplayPrecision, fuelMoved });
        }

        /// <summary>Runs the text the confirmation shows for a transaction the dry-run rejected.</summary>
        private static string DescribeSendWarning(object estimate)
        {
            return (string)OrchestratorType.GetMethod("DescribeSendWarning")
                .Invoke(null, new object[] { estimate, KcalDecimals });
        }

        /// <summary>
        /// Returns a quote of a dapp transaction whose dry-run rejected it. The offer and the
        /// expected bill are deliberately far apart, so a text can be checked for which of the two
        /// it shows.
        /// </summary>
        private static object AbortedDappQuote(string reason, ulong maxGas, ulong maxData, ulong expectedBill)
        {
            var estimateType = LoadedTypes.Find("Poltergeist.Wallet.WalletFeeEstimate");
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

            var method = ScriptEstimatorType.GetMethod("BuildScriptWithGasAsync");
            var task = (Task)method.Invoke(estimator.Script, new object[]
            {
                "testnet", "main", null, null, buildScript, NativeFeeKind.Script, null, BigInteger.Zero, 1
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

        // A failed dry run belongs to the transaction it was made for. The next quote asks the
        // node again, so a failure that passed by itself never leaves the transactions that follow
        // unchecked. Each quote sends a dry run that gets no answer twice.
        [Test]
        public void Tier2_FailureDoesNotSilenceTheNextQuote()
        {
            var tier2Calls = 0;
            var tier2 = new Func<string, Task<EstimateTransactionResult>>(_ =>
            {
                tier2Calls++;
                return Task.FromException<EstimateTransactionResult>(new Exception("503 estimate service unavailable"));
            });

            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", tier2);
            EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));
            EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));
            Assert.AreEqual(4, tier2Calls, "each quote sends its dry run twice, and the second quote asks the node again");
        }

        // A dry run that got no answer is sent once more, and the second answer prices the
        // transaction. A refusal as too heavy is never sent again, see
        // BuildScriptWithGas_ARefusedQuestionIsNotAskedAgain.
        [Test]
        public void Tier2_ADryRunWithoutAnAnswerIsSentOnceMore()
        {
            var calls = 0;
            var answersTheSecondTime = new Func<string, Task<EstimateTransactionResult>>(_ =>
                ++calls == 1
                    ? Task.FromException<EstimateTransactionResult>(new Exception("503 estimate service unavailable"))
                    : Task.FromResult(CompletedRun()));

            var estimate = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", answersTheSecondTime), MakeTransfer("PGL2.0.4"));

            Assert.AreEqual(2, calls);
            Assert.AreEqual(NodeBill, Prop<ulong>(estimate, "ExpectedGasBill"), "the bill comes from the second answer");
            Assert.IsTrue(Prop<bool>(estimate, "IsExact"));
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

            var warning = DescribeSendWarning(quote);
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

        // A KCAL transfer or burn takes its amount from the balance that pays the gas, and the chain
        // holds the gas offer back first. A wallet that sends all its KCAL therefore lacks the
        // offer. The rule refuses such a transaction and says how much it needs.
        [Test]
        public void BalanceRule_CountsTheKcalTheTransactionMoves()
        {
            var estimate = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("PGL2.0.4"));
            var offer = Prop<ulong>(estimate, "MaxGas");
            BigInteger moved = 100_000_000_000;

            var shortfall = DescribeShortfall(estimate, availableFuel: moved + offer - 1, availableDeposit: 0, fuelMoved: moved);

            Assert.IsNotNull(shortfall, "the balance covers the amount and not the amount with the offer");
            StringAssert.Contains("it moves", shortfall);
            Assert.IsNull(DescribeShortfall(estimate, availableFuel: moved + offer, availableDeposit: 0, fuelMoved: moved));
            Assert.IsNull(DescribeShortfall(estimate, availableFuel: offer, availableDeposit: 0),
                "a transaction that moves no KCAL needs the offer alone");
        }

        // A transaction that is covered and was not rejected produces no warning at all.
        [Test]
        public void AbortWarning_IsAbsentWithoutAVerdict()
        {
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var estimate = EstimateCarbon(estimator, MakeTransfer("PGL2.0.4"));

            Assert.IsNull(DescribeSendWarning(estimate));
        }

        // A native transfer holds its amount in a 64-bit field that the chain reads as a signed
        // number, so 2^63 atoms or more go as a VM script. For a token with 18 decimals that is
        // 9.2234 tokens, an amount users send.
        [Test]
        public void NativeTransfer_CarriesAmountsUpToTheSignedLimit()
        {
            var fits = LoadedTypes.Find("Poltergeist.Wallet.WalletTransferService")
                .GetMethod("FitsNativeTransfer", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(fits, "Failed to find WalletTransferService.FitsNativeTransfer.");
            bool Fits(BigInteger amount) => (bool)fits.Invoke(null, new object[] { amount });

            Assert.IsTrue(Fits(1));
            Assert.IsTrue(Fits(long.MaxValue));
            Assert.IsFalse(Fits(new BigInteger(long.MaxValue) + 1), "the chain refuses 2^63 atoms in a native transfer");
            Assert.IsFalse(Fits(ulong.MaxValue));
            Assert.IsFalse(Fits(0));
        }

        // "Max" of a stake keeps the deposit of one storage row only when staking all available SOUL
        // makes the account a new Soul Master: its stake is below the threshold and reaches it with
        // that SOUL. Only then does the chain create the paid row of the membership. Every other
        // stake takes all available SOUL. The threshold is 50000 SOUL, and SOUL has 8 decimals.
        [Test]
        public void MaxStake_KeepsTheDepositOnlyForANewSoulMaster()
        {
            var maxStakeFor = LoadedTypes.Find("Poltergeist.Wallet.WalletStakeService")
                .GetMethod("MaxStakeFor", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(maxStakeFor, "Failed to find WalletStakeService.MaxStakeFor.");
            var soulMasterThreshold = new BigInteger(5_000_000_000_000);
            BigInteger MaxStake(BigInteger available, BigInteger staked) => (BigInteger)maxStakeFor.Invoke(null, new object[] { available, staked, soulMasterThreshold, DataEscrowPerRow });

            Assert.AreEqual(new BigInteger(9_721_600_000), MaxStake(new BigInteger(9_721_600_000), BigInteger.Zero), "97.216 SOUL stay below the threshold, so all of it is staked");
            Assert.AreEqual(new BigInteger(4_999_999_999_999), MaxStake(new BigInteger(4_999_999_999_999), BigInteger.Zero), "one atom below the threshold creates no row");
            Assert.AreEqual(new BigInteger(4_999_999_800_000), MaxStake(new BigInteger(5_000_000_000_000), BigInteger.Zero), "exactly 50000 SOUL reach the threshold, so 0.002 SOUL stays available");
            Assert.AreEqual(new BigInteger(1_999_800_000), MaxStake(new BigInteger(2_000_000_000), new BigInteger(4_999_000_000_000)), "20 SOUL raise a stake of 49990 SOUL above the threshold, so 0.002 SOUL stays available");
            Assert.AreEqual(new BigInteger(1_000_000_000), MaxStake(new BigInteger(1_000_000_000), new BigInteger(5_000_000_000_000)), "a stake of 50000 SOUL already met the threshold, so all 10 SOUL are staked");
            Assert.AreEqual(BigInteger.Zero, MaxStake(new BigInteger(100_000), new BigInteger(4_999_999_900_000)), "0.001 SOUL that would reach the threshold cannot pay the deposit");
        }

        // "Max" of a KCAL send subtracts the gas offer the planner gives the transfer. That offer has
        // to be the ceiling the estimate of the same message sets, with the user's margin, and the
        // node is not asked for it.
        [Test]
        public void PlanGasOffer_IsTheCeilingOfTheEstimateAndAsksNoNode()
        {
            var calls = 0;
            Func<string, Task<EstimateTransactionResult>> node = _ =>
            {
                calls++;
                return Task.FromResult(CompletedRun());
            };
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", node, offerMarginPercent: 10);
            var tx = MakeTransfer("PGLTEST");

            var offer = ((Task<ulong>)CarbonEstimatorType.GetMethod("PlanGasOfferAsync").Invoke(estimator.Carbon, new object[] { tx })).GetAwaiter().GetResult();
            Assert.AreEqual(0, calls, "the offer is priced without the node");

            var estimate = EstimateCarbon(estimator, tx);
            Assert.AreEqual(Prop<ulong>(estimate, "MaxGas"), offer, "the offer is the ceiling the estimate puts into the message");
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
                var method = DappEstimatorType.GetMethod("EstimateDappScriptAsync");
                AwaitEstimate(method.Invoke(estimator.Dapp, new object[] { "testnet", "main", script, tooLong, null }));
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

            var method = ScriptEstimatorType.GetMethod("BuildScriptWithGasAsync");
            Func<BigInteger, BigInteger, byte[]> buildScript = (price, limit) =>
            {
                var sb = new ScriptBuilder();
                sb.AllowGas(payer.Address, Address.Null, price, limit);
                sb.TransferTokens("KCAL", payer.Address, Address.Null, 1000);
                sb.SpendGas(payer.Address);
                return sb.EndScript();
            };

            var task = (Task)method.Invoke(estimator.Script, new object[]
            {
                "testnet", "main", null, payer.Address.GetPublicKey(), buildScript, NativeFeeKind.Script, null, BigInteger.Zero, 1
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
            var draftType = LoadedTypes.Find("Poltergeist.Wallet.WalletTransactionDraft");
            var forCarbon = draftType.GetMethod("ForCarbon");
            var draft = forCarbon.Invoke(null, new object[] { "burn", new TxMsg(), "main", quote, null });

            var needsQuestion = OrchestratorType.GetMethod("NeedsSendAnywayConfirmation");
            var phantasma = Enum.Parse(LoadedTypes.Find("Poltergeist.PlatformKind"), "Phantasma");

            Assert.IsTrue((bool)needsQuestion.Invoke(null, new[] { draft, phantasma }),
                "a dapp draft with a verdict has to be asked about, like the wallet's own");

            var quiet = forCarbon.Invoke(null, new object[] { "burn", new TxMsg(), "main", QuoteWithoutAVerdict(), null });
            Assert.IsFalse((bool)needsQuestion.Invoke(null, new[] { quiet, phantasma }),
                "a draft the dry run did not reject must not raise a question");
        }

        /// <summary>Returns a dapp quote the dry-run accepted.</summary>
        private static object QuoteWithoutAVerdict()
        {
            var estimateType = LoadedTypes.Find("Poltergeist.Wallet.WalletFeeEstimate");
            return estimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { 5_000_000_000UL, 200_000UL });
        }

        // The Link path that carries a prebuilt transaction signs it, and sometimes sends it. Both
        // are refused when the payload does not fit the field, before the user is asked anything.
        // The quote path of that flow swallows a pricing failure and shows "Fee: unknown", so
        // without this check the transaction went on to the node.
        [Test]
        public void PrebuiltTransaction_WithAnOversizedPayloadIsRefusedBeforeThePrompt()
        {
            var connectorType = LoadedTypes.Find("Poltergeist.WalletConnector");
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

            var method = ScriptEstimatorType.GetMethod("BuildScriptWithGasAsync");
            var task = (Task)method.Invoke(estimator.Script, new object[]
            {
                "testnet", "main", null, null, buildScript, NativeFeeKind.Script, null, BigInteger.Zero, 1
            });
            task.GetAwaiter().GetResult();
            var result = task.GetType().GetProperty("Result").GetValue(task);
            var estimate = result.GetType().GetField("Item2").GetValue(result);

            var plain = MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2);
            var plainTask = (Task)method.Invoke(plain.Script, new object[]
            {
                "testnet", "main", null, null, buildScript, NativeFeeKind.Script, null, BigInteger.Zero, 1
            });
            plainTask.GetAwaiter().GetResult();
            var plainEstimate = plainTask.GetType().GetProperty("Result").GetValue(plainTask).GetType()
                .GetField("Item2").GetValue(plainTask.GetType().GetProperty("Result").GetValue(plainTask));

            Assert.AreEqual(calls[1], Prop<BigInteger>(estimate, "ScriptGasLimit"),
                "the script must be built with the ceiling the estimate reports");
            Assert.Greater(Prop<ulong>(estimate, "MaxGas"), Prop<ulong>(plainEstimate, "MaxGas"),
                "the margin has to reach the ceiling of a script as well");
        }

        // The payer's balance, and the bill and the recommendation of a node for a script. The
        // recommendation is the bill plus the node's own margin. Round numbers, no network.
        private const ulong PayerBalance = 100_000_000_000;
        private const ulong NodeBill = 1_000_000_000;
        private const ulong NodeCeiling = 1_150_000_000;

        private static EstimateTransactionResult CompletedRun()
        {
            return new EstimateTransactionResult
            {
                WouldAbort = false,
                GasBillKcalBase = NodeBill.ToString(),
                DataRows = "0",
                DataEscrowAtoms = "0",
                DataRefundAtoms = "0",
                RecommendedMaxGas = NodeCeiling.ToString(),
                RecommendedMaxData = "0"
            };
        }

        /// <summary>
        /// Returns a dry run that completes with the bill and the recommendation above, and records
        /// the gas offer of every envelope it is asked about.
        /// </summary>
        private static Func<string, Task<EstimateTransactionResult>> CompletingNode(System.Collections.Generic.List<ulong> offers)
        {
            return txData =>
            {
                offers.Add(CarbonBlob.New<SignedTxMsg>(Base16.Decode(txData)).msg.maxGas);
                return Task.FromResult(CompletedRun());
            };
        }

        /// <summary>
        /// Builds a KCAL transfer script through BuildScriptWithGasAsync with a real payer, so the
        /// dry runs are attempted. Returns the gas limits the script was built with, in order, and
        /// the estimate.
        /// </summary>
        private static (System.Collections.Generic.List<BigInteger> limits, object estimate) BuildTransferScript(Estimators estimator, BigInteger fuelMoved = default, int operationCount = 1)
        {
            var payer = PhantasmaKeys.Generate();
            var limits = new System.Collections.Generic.List<BigInteger>();
            Func<BigInteger, BigInteger, byte[]> buildScript = (price, limit) =>
            {
                limits.Add(limit);
                var sb = new ScriptBuilder();
                sb.AllowGas(payer.Address, Address.Null, price, limit);
                sb.TransferTokens("KCAL", payer.Address, Address.Null, 1000);
                sb.SpendGas(payer.Address);
                return sb.EndScript();
            };

            var method = ScriptEstimatorType.GetMethod("BuildScriptWithGasAsync");
            var task = (Task)method.Invoke(estimator.Script, new object[]
            {
                "testnet", "main", null, payer.Address.GetPublicKey(), buildScript, NativeFeeKind.Script, null, fuelMoved, operationCount
            });
            task.GetAwaiter().GetResult();
            var result = task.GetType().GetProperty("Result").GetValue(task);
            return (limits, result.GetType().GetField("Item2").GetValue(result));
        }

        // Tier-1 has no formula for the work of a script, only a flat allowance, so the node says
        // what the script costs. The question offers the payer's whole balance, because the dry run
        // holds the offer back first and a run that stops at a lower ceiling tells nothing about
        // the bill. The node's recommendation becomes the ceiling of the script the user signs.
        // That script differs from the question only in its limit, so the node is asked once, and
        // the question's bill is shown as a bound.
        [Test]
        public void BuildScriptWithGas_TakesTheCeilingFromTheNode()
        {
            var offers = new System.Collections.Generic.List<ulong>();
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers), availableFuel: PayerBalance);

            var (limits, estimate) = BuildTransferScript(estimator);

            Assert.AreEqual(3, limits.Count, "the script is built three times: the sizing probe, the question, the final script");
            Assert.AreEqual(1, offers.Count, "the node is asked once, about the question");
            Assert.AreEqual(PayerBalance, offers[0], "the question offers the payer's whole balance");
            Assert.AreEqual(new BigInteger(NodeCeiling), limits.Last(), "the script the user signs declares the node's ceiling");
            Assert.AreEqual(NodeCeiling, Prop<ulong>(estimate, "MaxGas"), "the offer the wallet checks is the ceiling the script declares");
            Assert.AreEqual(NodeBill, Prop<ulong>(estimate, "ExpectedGasBill"));
            Assert.IsFalse(Prop<bool>(estimate, "IsExact"), "the bill was measured on the question, whose limit is a longer number");
            Assert.AreEqual("None", WarningOf(estimate));
        }

        // The question completed with the payer's balance as its offer, so that offer covers the
        // bill. The node's recommendation is the bill plus 15 percent, and a payer who holds less
        // than that still sends the transaction: the ceiling is cut down to the offer. Here the
        // balance of 1,100,000,000 lies between the bill of 1,000,000,000 and the recommendation
        // of 1,150,000,000.
        [Test]
        public void BuildScriptWithGas_CapsTheCeilingAtTheOfferOfTheQuestion()
        {
            const ulong balance = 1_100_000_000;
            var offers = new System.Collections.Generic.List<ulong>();
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers), availableFuel: balance);

            var (limits, estimate) = BuildTransferScript(estimator);

            Assert.AreEqual(balance, offers[0]);
            Assert.AreEqual(new BigInteger(balance), limits.Last(), "the script declares the offer the run completed with");
            Assert.AreEqual(balance, Prop<ulong>(estimate, "MaxGas"));
            Assert.IsNull(DescribeShortfall(estimate, availableFuel: balance, availableDeposit: 0),
                "the payer holds the whole ceiling, so the wallet does not refuse the transaction");
        }

        // The dry run holds the whole offer back before the script runs. A script that moves KCAL
        // itself would then find nothing to move, so the question offers the balance minus that
        // amount.
        [Test]
        public void BuildScriptWithGas_OffersTheBalanceMinusTheKcalTheScriptMoves()
        {
            var offers = new System.Collections.Generic.List<ulong>();
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers), availableFuel: PayerBalance);

            BuildTransferScript(estimator, fuelMoved: 30_000_000_000);

            Assert.AreEqual(PayerBalance - 30_000_000_000, offers[0]);
        }

        // A script that moves the whole balance leaves nothing to offer. The node is not asked, the
        // Tier-1 ceiling stands, and the dry run of the final script is the only one.
        [Test]
        public void BuildScriptWithGas_AsksNothingWhenTheScriptMovesTheWholeBalance()
        {
            var offers = new System.Collections.Generic.List<ulong>();
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers), availableFuel: PayerBalance);

            var (limits, _) = BuildTransferScript(estimator, fuelMoved: PayerBalance);

            Assert.AreEqual(2, limits.Count, "no question: the sizing probe and the final script only");
            Assert.AreEqual(1, offers.Count);
            Assert.AreEqual((ulong)limits.Last(), offers[0], "the only dry run is the one of the final script");
        }

        // The user's margin goes on top of the node's ceiling, as on every other offer. 10 percent
        // of 1150000000 is 115000000.
        [Test]
        public void BuildScriptWithGas_AddsTheMarginToTheNodesCeiling()
        {
            var offers = new System.Collections.Generic.List<ulong>();
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers), offerMarginPercent: 10, availableFuel: PayerBalance);

            var (limits, estimate) = BuildTransferScript(estimator);

            Assert.AreEqual(new BigInteger(1_265_000_000UL), limits.Last());
            Assert.AreEqual(1_265_000_000UL, Prop<ulong>(estimate, "MaxGas"));
        }

        // The margin goes on top of the node's ceiling, and the result is still cut down to the
        // offer the question completed with. With 10 percent the ceiling would be 1,265,000,000,
        // above the balance of 1,200,000,000, so the script declares the balance. The run
        // completed with that offer, so the offer covers the bill.
        [Test]
        public void BuildScriptWithGas_CapsTheMarginAtTheOfferOfTheQuestion()
        {
            const ulong balance = 1_200_000_000;
            var offers = new System.Collections.Generic.List<ulong>();
            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers), offerMarginPercent: 10, availableFuel: balance);

            var (limits, estimate) = BuildTransferScript(estimator);

            Assert.AreEqual(balance, offers[0]);
            Assert.AreEqual(new BigInteger(balance), limits.Last(), "the margin does not lift the ceiling above the offer of the question");
            Assert.AreEqual(balance, Prop<ulong>(estimate, "MaxGas"));
        }

        // The node takes the ceiling of a script transaction out of the script's AllowGas call. The
        // question is a copy of the script whose limit is the payer's balance, so its envelope has to
        // offer the ceiling that copy declares. When the two differ, the node answers "gas mismatch"
        // to every script the wallet asks about.
        [Test]
        public void BuildScriptWithGas_TheQuestionDeclaresTheCeilingItsEnvelopeOffers()
        {
            var envelopes = new System.Collections.Generic.List<SignedTxMsg>();
            var node = new Func<string, Task<EstimateTransactionResult>>(txData =>
            {
                envelopes.Add(CarbonBlob.New<SignedTxMsg>(Base16.Decode(txData)));
                return Task.FromResult(CompletedRun());
            });

            BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", node, availableFuel: PayerBalance));

            Assert.AreEqual(1, envelopes.Count, "the node is asked once, about the question");
            var question = envelopes[0].msg;
            var script = ((TxMsgPhantasma)question.msg).script;
            var readCeiling = DryRunType.GetMethod("TryReadScriptGasCeiling", BindingFlags.NonPublic | BindingFlags.Static);
            var arguments = new object[] { script, 0UL };
            Assert.IsTrue((bool)readCeiling.Invoke(null, arguments), "the question's script declares a ceiling");
            Assert.AreEqual(PayerBalance, question.maxGas, "the question offers the payer's whole balance");
            Assert.AreEqual(question.maxGas, (ulong)arguments[1], "the script declares the ceiling its envelope offers");
        }

        // A run that does not complete even with the whole balance as its offer says nothing about
        // the bill. The script keeps the Tier-1 ceiling it would have without any node, and the
        // final dry run reports the verdict.
        [Test]
        public void BuildScriptWithGas_KeepsTheTier1CeilingWhenTheNodeCannotFinish()
        {
            var aborting = new Func<string, Task<EstimateTransactionResult>>(_ => Task.FromResult(new EstimateTransactionResult
            {
                WouldAbort = true,
                AbortReason = "gas fees",
                GasBillKcalBase = "0",
                DataRows = "0",
                DataEscrowAtoms = "0",
                DataRefundAtoms = "0"
            }));

            var (_, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", aborting, availableFuel: PayerBalance));
            var (_, tier1Only) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2));

            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxGas"), Prop<ulong>(estimate, "MaxGas"));
            Assert.AreEqual("gas fees", Prop<string>(estimate, "AbortReason"));
        }

        // The node priced the question. A second request about the final script is not made, so a
        // node that would fail it changes nothing: the question's numbers are shown as a bound, and
        // a script of several operations, here 50 NFTs, carries no warning.
        [Test]
        public void BuildScriptWithGas_DoesNotAskAgainAfterAPricedQuestion()
        {
            var calls = 0;
            var answersOnce = new Func<string, Task<EstimateTransactionResult>>(_ =>
                ++calls == 1
                    ? Task.FromResult(CompletedRun())
                    : Task.FromException<EstimateTransactionResult>(new Exception("network failure")));

            var (_, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", answersOnce, availableFuel: PayerBalance), operationCount: 50);

            Assert.AreEqual(1, calls);
            Assert.AreEqual(NodeCeiling, Prop<ulong>(estimate, "MaxGas"));
            Assert.AreEqual(NodeBill, Prop<ulong>(estimate, "ExpectedGasBill"), "the bill the question returned is shown");
            Assert.IsFalse(Prop<bool>(estimate, "IsExact"), "a bill measured on the longer question script is a bound");
            Assert.IsNull(Prop<string>(estimate, "AbortReason"));
            Assert.AreEqual("None", WarningOf(estimate), "the node priced the question, so the script needs no warning");
            Assert.IsNull(DescribeSendWarning(estimate));
        }

        // A node that gives no answer to the question is not asked about the final script. The
        // question was already sent twice. The script keeps the Tier-1 ceiling, and a script of
        // one operation goes without a warning.
        [Test]
        public void BuildScriptWithGas_AQuestionWithoutAnAnswerIsNotAskedAgain()
        {
            var calls = 0;
            var silent = new Func<string, Task<EstimateTransactionResult>>(_ =>
            {
                calls++;
                return Task.FromException<EstimateTransactionResult>(new Exception("503 estimate service unavailable"));
            });

            var (_, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", silent, availableFuel: PayerBalance));
            var (_, tier1Only) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2));

            Assert.AreEqual(2, calls, "the question twice, and nothing about the final script");
            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxGas"), Prop<ulong>(estimate, "MaxGas"));
            Assert.AreEqual("None", WarningOf(estimate));
        }

        // The question can fail because of the question itself: its offer is the cached balance,
        // and the node refuses to hold back more than the payer really has. The final script, with
        // its Tier-1 ceiling, is therefore dry-run once, and its own answer is the one shown. Here
        // the question aborts and the final script completes.
        [Test]
        public void BuildScriptWithGas_AnAbortedQuestionGetsTheVerdictOfTheFinalScript()
        {
            var offers = new System.Collections.Generic.List<ulong>();
            var questionFailsFirst = new Func<string, Task<EstimateTransactionResult>>(txData =>
            {
                offers.Add(CarbonBlob.New<SignedTxMsg>(Base16.Decode(txData)).msg.maxGas);
                return Task.FromResult(offers.Count == 1
                    ? new EstimateTransactionResult { WouldAbort = true, AbortReason = "FeeEscrow failure", GasBillKcalBase = "0", DataRows = "0", DataEscrowAtoms = "0", DataRefundAtoms = "0" }
                    : CompletedRun());
            });

            var (limits, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", questionFailsFirst, availableFuel: PayerBalance));
            var (_, tier1Only) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2));

            Assert.AreEqual(2, offers.Count, "the question, then the final script");
            Assert.AreEqual((ulong)limits.Last(), offers[1], "the second dry run is the one of the script the user signs");
            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxGas"), Prop<ulong>(estimate, "MaxGas"), "the final script keeps the Tier-1 ceiling");
            Assert.AreEqual(NodeBill, Prop<ulong>(estimate, "ExpectedGasBill"));
            Assert.IsTrue(Prop<bool>(estimate, "IsExact"), "the final script's own dry run is exact");
            Assert.AreEqual("None", WarningOf(estimate), "the abort of the question says nothing about the final script");
        }

        // The question aborts, and the dry run of the final script then gets no answer. The
        // question's verdict is the only thing the node said about this script, so the estimate
        // keeps it and the confirmation asks before it sends. Without it a script of one operation
        // would go out with no warning, and the reason would stand only in the log.
        [Test]
        public void BuildScriptWithGas_AnAbortedQuestionKeepsItsVerdictWhenTheFinalScriptGetsNoAnswer()
        {
            var calls = 0;
            var abortsThenFails = new Func<string, Task<EstimateTransactionResult>>(_ =>
                ++calls == 1
                    ? Task.FromResult(new EstimateTransactionResult { WouldAbort = true, AbortReason = "minimum stake duration not met", GasBillKcalBase = "0", DataRows = "0", DataEscrowAtoms = "0", DataRefundAtoms = "0" })
                    : Task.FromException<EstimateTransactionResult>(new Exception("network failure")));

            var (_, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", abortsThenFails, availableFuel: PayerBalance));
            var (_, tier1Only) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2));

            Assert.AreEqual(3, calls, "the question, then the final script twice");
            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxGas"), Prop<ulong>(estimate, "MaxGas"), "the final script keeps the Tier-1 ceiling");
            Assert.AreEqual("ExpectedToFail", WarningOf(estimate));
            Assert.AreEqual("minimum stake duration not met", Prop<string>(estimate, "AbortReason"));
            StringAssert.Contains("minimum stake duration not met", DescribeSendWarning(estimate));
        }

        // Stands in for the node's refusal of a script above its work budget. The RPC answers it
        // with HTTP 400 and this sentence, and the SDK hands the sentence over inside the message.
        private static Func<string, Task<EstimateTransactionResult>> TooHeavyNode =>
            _ => Task.FromException<EstimateTransactionResult>(new Exception(
                "HTTP/1.1 400 Bad Request\nResponse code: 400\nError message: Transaction too heavy to estimate: VM work budget exceeded"));

        // The node refusing to run a script says something about the script and nothing about
        // the service. The estimate carries that refusal, keeps the Tier-1 ceiling, and holds no
        // verdict, because the node never ran the script.
        [Test]
        public void Tier2_TooHeavyIsAVerdictAboutTheScriptAndNotAnOutage()
        {
            var (_, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", TooHeavyNode, availableFuel: PayerBalance));
            var (_, tier1Only) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2));

            Assert.AreEqual("CannotEstimate", WarningOf(estimate));
            Assert.IsNull(Prop<string>(estimate, "AbortReason"), "the node ran nothing, so there is no verdict");
            Assert.IsFalse(Prop<bool>(estimate, "IsExact"));
            Assert.AreEqual(Prop<ulong>(tier1Only, "MaxGas"), Prop<ulong>(estimate, "MaxGas"));
            Assert.AreEqual("None", WarningOf(tier1Only), "a failed request is not a refusal");
        }

        // A Carbon message is priced by the chain's own formula, so a node that refuses to dry-run it
        // because it is above the node's work budget changes nothing: the planned numbers and their
        // exactness stay, and there is no warning. A transfer of very many NFTs in one message can
        // be refused that way.
        [Test]
        public void CarbonEstimate_ARefusalOfTheNodeKeepsThePlannedFee()
        {
            var refused = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", TooHeavyNode), MakeTransfer("PGL2.0.4"));
            var planned = EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("PGL2.0.4"));

            Assert.AreEqual("None", WarningOf(refused));
            Assert.AreEqual(Prop<ulong>(planned, "MaxGas"), Prop<ulong>(refused, "MaxGas"));
            Assert.AreEqual(Prop<ulong>(planned, "ExpectedGasBill"), Prop<ulong>(refused, "ExpectedGasBill"));
            Assert.AreEqual(Prop<bool>(planned, "IsExact"), Prop<bool>(refused, "IsExact"),
                "the refusal does not turn the plan into a bound");
        }

        // A dapp built with an older SDK can offer less gas than the chain charges. The wallet's
        // own plan of a KCAL transfer is exact, so it knows such a transaction aborts. When the node
        // gives no answer, or refuses to run the message, that plan is the only thing that can warn
        // the user. Here the offer is one kcal-base short.
        [Test]
        public void DappCarbon_AnOfferBelowTheExactPlanWarns()
        {
            var planned = Prop<ulong>(EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("dapp")), "MaxGas");
            var tx = MakeTransfer("dapp");
            tx.maxGas = planned - 1;

            foreach (var node in new[] { NoTier2, TooHeavyNode })
            {
                var quote = EstimateDappCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", node), tx);

                Assert.AreEqual("ExpectedToFail", WarningOf(quote));
                StringAssert.Contains("below what the network charges", Prop<string>(quote, "AbortReason"));
                Assert.AreEqual(planned - 1, Prop<ulong>(quote, "MaxGas"), "the dapp's own ceiling is never changed");
            }
        }

        // An offer that covers the plan carries no warning. An offer left at zero carries none
        // either: the quote uses the offer the SDK plans for it before it signs it.
        [Test]
        public void DappCarbon_AnOfferThatCoversThePlanOrIsZeroDoesNotWarn()
        {
            var planned = Prop<ulong>(EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("dapp")), "MaxGas");
            foreach (var offer in new[] { planned, 0UL })
            {
                var tx = MakeTransfer("dapp");
                tx.maxGas = offer;

                var quote = EstimateDappCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), tx);

                Assert.AreEqual("None", WarningOf(quote), $"offer {offer}");
            }
        }

        // A dapp on the legacy Link protocol can leave the gas offer at zero, and the SDK plans the
        // message before it signs it. The quote and the dry run use that planned offer. A dry run
        // of the offer of zero would report a failure for a message that is never sent.
        [Test]
        public void DappCarbon_AnOfferOfZeroIsQuotedAndDryRunWithThePlannedOffer()
        {
            var planned = Prop<ulong>(EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("dapp")), "MaxGas");
            var offers = new System.Collections.Generic.List<ulong>();
            var tx = MakeTransfer("dapp");
            tx.maxGas = 0;

            var quote = EstimateDappCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(offers)), tx);

            Assert.AreEqual(new[] { planned }, offers.ToArray(), "the node is asked about the planned offer");
            Assert.AreEqual(planned, Prop<ulong>(quote, "MaxGas"), "the prompt shows the planned offer");
            Assert.AreEqual(NodeBill, Prop<ulong>(quote, "ExpectedGasBill"));
            Assert.AreEqual("None", WarningOf(quote));
        }

        // A message that leaves its offer at zero and that the planner cannot price offline gets
        // no quote. An NFT burn is one: its price depends on what the NFT holds, which the SDK reads
        // from the chain only when it signs the message.
        [Test]
        public void DappCarbon_AnOfferOfZeroThePlannerCannotPriceGetsNoQuote()
        {
            var burn = MakeTransfer("dapp");
            burn.type = TxTypes.BurnNonFungible;
            burn.msg = new TxMsgBurnNonFungible { tokenId = CustomTokenId, instanceId = 1 };
            burn.maxGas = 0;

            Assert.Throws<InvalidOperationException>(() => EstimateDappCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(new System.Collections.Generic.List<ulong>())), burn));
        }

        // Where the node answers, its own verdict is shown, in its own words, in place of the
        // warning the plan gave.
        [Test]
        public void DappCarbon_TheNodesVerdictReplacesTheWarningOfThePlan()
        {
            var planned = Prop<ulong>(EstimateCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2), MakeTransfer("dapp")), "MaxGas");
            var tx = MakeTransfer("dapp");
            tx.maxGas = planned - 1;
            var aborting = new Func<string, Task<EstimateTransactionResult>>(_ => Task.FromResult(new EstimateTransactionResult
            {
                WouldAbort = true,
                AbortReason = "gas fees",
                GasBillKcalBase = "0",
                DataRows = "0",
                DataEscrowAtoms = "0",
                DataRefundAtoms = "0"
            }));

            var quote = EstimateDappCarbon(MakeEstimator(DefaultProvider(), "PGLTEST", aborting), tx);

            Assert.AreEqual("ExpectedToFail", WarningOf(quote));
            Assert.AreEqual("gas fees", Prop<string>(quote, "AbortReason"));
        }

        // Nothing but the node can price a script. When the node refuses to dry-run a script a dapp
        // sent, the user is warned, the same as for a script the wallet built.
        [Test]
        public void DappScript_ARefusalOfTheNodeStillWarns()
        {
            var payer = PhantasmaKeys.Generate();
            var sb = new ScriptBuilder();
            sb.AllowGas(payer.Address, Address.Null, 1, 5_000_000_000);
            sb.TransferTokens("KCAL", payer.Address, Address.Null, 1000);
            sb.SpendGas(payer.Address);

            var estimator = MakeEstimator(DefaultProvider(), "PGLTEST", TooHeavyNode);
            var estimate = AwaitEstimate(DappEstimatorType.GetMethod("EstimateDappScriptAsync")
                .Invoke(estimator.Dapp, new object[] { "testnet", "main", sb.EndScript(), null, payer.Address.GetPublicKey() }));

            Assert.AreEqual("CannotEstimate", WarningOf(estimate));
        }

        // The node refuses a script above its work budget whatever the offer, so the final script
        // would be refused the same way. The refusal of the question is enough: the node is asked
        // once, and the group is marked for halving even if a second request would fail for
        // another reason.
        [Test]
        public void BuildScriptWithGas_ARefusedQuestionIsNotAskedAgain()
        {
            var calls = 0;
            var refusesOnce = new Func<string, Task<EstimateTransactionResult>>(txData =>
                ++calls == 1
                    ? TooHeavyNode(txData)
                    : Task.FromException<EstimateTransactionResult>(new Exception("network failure")));

            var (_, estimate) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", refusesOnce, availableFuel: PayerBalance), operationCount: 100);

            Assert.AreEqual(1, calls);
            Assert.AreEqual("CannotEstimate", WarningOf(estimate), "the services halve a group on this warning");
            Assert.IsTrue(Prop<bool>(estimate, "IsRefusedAsTooHeavy"), "the property the NFT services halve on");
        }

        // The NFT services split a group only when the node could not run its script at all. A
        // group the node ran fits its work budget, so a priced script and a script the node expects
        // to fail both stay whole.
        [Test]
        public void IsRefusedAsTooHeavy_IsFalseForAScriptTheNodeRan()
        {
            var failingNode = new Func<string, Task<EstimateTransactionResult>>(_ => Task.FromResult(new EstimateTransactionResult
            {
                WouldAbort = true,
                AbortReason = "balance",
                GasBillKcalBase = "0",
                DataRows = "0",
                DataEscrowAtoms = "0",
                DataRefundAtoms = "0"
            }));

            var (_, priced) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(new System.Collections.Generic.List<ulong>()), availableFuel: PayerBalance));
            var (_, failing) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", failingNode, availableFuel: PayerBalance));

            Assert.AreEqual("None", WarningOf(priced));
            Assert.AreEqual("ExpectedToFail", WarningOf(failing));
            Assert.IsFalse(Prop<bool>(priced, "IsRefusedAsTooHeavy"));
            Assert.IsFalse(Prop<bool>(failing, "IsRefusedAsTooHeavy"));
        }

        // A script the node could not price is sent only after the user was warned, and the
        // warning names the most it can cost, which is the offer.
        [Test]
        public void SendWarning_NamesAScriptTheNodeCannotEstimate()
        {
            // 5,000,000,000 kcal-base is 0.5 KCAL at 10 decimals.
            var estimateType = LoadedTypes.Find("Poltergeist.Wallet.WalletFeeEstimate");
            var estimate = estimateType.GetMethod("FromDeclaredScriptCeiling").Invoke(null, new object[] { 5_000_000_000UL });
            estimate = estimateType.GetMethod("WithCannotEstimate").Invoke(estimate, null);

            var warning = DescribeSendWarning(estimate);
            StringAssert.Contains("cannot estimate", warning);
            StringAssert.Contains("0.5 " + DomainSettings.FuelTokenSymbol, warning, "the offer is the most such a transaction can cost");

            var forScript = LoadedTypes.Find("Poltergeist.Wallet.WalletTransactionDraft").GetMethod("ForSingleScript");
            var draft = forScript.Invoke(null, new object[] { "transfer", new byte[] { 1 }, "main", estimate, ProofOfWork.None, null, null });
            var phantasma = Enum.Parse(LoadedTypes.Find("Poltergeist.PlatformKind"), "Phantasma");
            Assert.IsTrue((bool)OrchestratorType.GetMethod("NeedsSendAnywayConfirmation").Invoke(null, new[] { draft, phantasma }),
                "a script the node could not price is asked about before it is sent");
        }

        // The node's work budget is a setting of the node that nothing publishes, so a group the
        // node refuses is halved until the node prices it, and the order of the selection is kept.
        // The groups after it start at the size the node priced. Here the node refuses every group
        // above 30 items.
        [Test]
        public void NftGroups_AreHalvedUntilTheNodePricesThem()
        {
            var builderType = LoadedTypes.Find("Poltergeist.Wallet.WalletNftTransactionBuilder");
            var builder = Activator.CreateInstance(builderType);
            var ids = Enumerable.Range(0, 100).Select(i => $"id{i:D3}").ToList();
            var askedSizes = new System.Collections.Generic.List<int>();
            Func<System.Collections.Generic.IReadOnlyList<string>, Task<string>> priceGroup = group =>
            {
                askedSizes.Add(group.Count);
                return Task.FromResult(group.Count > 30 ? null : group[0] + ".." + group[group.Count - 1]);
            };
            Func<string, bool> tooHeavy = priced => priced == null;

            var task = (Task)builderType.GetMethod("PriceInGroupsAsync").MakeGenericMethod(typeof(string))
                .Invoke(builder, new object[] { ids, priceGroup, tooHeavy });
            task.GetAwaiter().GetResult();
            var groups = (System.Collections.Generic.List<string>)task.GetType().GetProperty("Result").GetValue(task);

            CollectionAssert.AreEqual(new[] { 100, 50, 25, 25, 25, 25 }, askedSizes, "the whole group, its half, then groups of the size the node priced");
            CollectionAssert.AreEqual(new[] { "id000..id024", "id025..id049", "id050..id074", "id075..id099" }, groups);
        }

        // One refusal teaches the size for the whole selection: with the node refusing every group
        // above 60 items, 250 NFTs cost one refusal and five groups of 50. Each chunk of 100 used to
        // start whole, so every chunk paid its own refusal.
        [Test]
        public void NftGroups_AfterARefusalTheRestStartAtThePricedSize()
        {
            var builderType = LoadedTypes.Find("Poltergeist.Wallet.WalletNftTransactionBuilder");
            var builder = Activator.CreateInstance(builderType);
            var ids = Enumerable.Range(0, 250).Select(i => $"id{i:D3}").ToList();
            var askedSizes = new System.Collections.Generic.List<int>();
            Func<System.Collections.Generic.IReadOnlyList<string>, Task<string>> priceGroup = group =>
            {
                askedSizes.Add(group.Count);
                return Task.FromResult(group.Count > 60 ? null : group[0] + ".." + group[group.Count - 1]);
            };
            Func<string, bool> tooHeavy = priced => priced == null;

            var task = (Task)builderType.GetMethod("PriceInGroupsAsync").MakeGenericMethod(typeof(string))
                .Invoke(builder, new object[] { ids, priceGroup, tooHeavy });
            task.GetAwaiter().GetResult();
            var groups = (System.Collections.Generic.List<string>)task.GetType().GetProperty("Result").GetValue(task);

            CollectionAssert.AreEqual(new[] { 100, 50, 50, 50, 50, 50 }, askedSizes, "one refusal, then groups of 50");
            CollectionAssert.AreEqual(new[] { "id000..id049", "id050..id099", "id100..id149", "id150..id199", "id200..id249" }, groups);
        }

        // One NFT the node refuses even alone says nothing about the items after it. The groups
        // after it go back to the largest size the node priced, here 2, and do not stay at one item
        // each. The node refuses every group with id003 in it and every group above 4 items.
        [Test]
        public void NftGroups_ASingleRefusedItemDoesNotShrinkTheGroupsAfterIt()
        {
            var builderType = LoadedTypes.Find("Poltergeist.Wallet.WalletNftTransactionBuilder");
            var builder = Activator.CreateInstance(builderType);
            var ids = Enumerable.Range(0, 10).Select(i => $"id{i:D3}").ToList();
            var askedSizes = new System.Collections.Generic.List<int>();
            Func<System.Collections.Generic.IReadOnlyList<string>, Task<string>> priceGroup = group =>
            {
                askedSizes.Add(group.Count);
                var refused = group.Count > 4 || group.Contains("id003");
                return Task.FromResult(refused ? null : group[0] + ".." + group[group.Count - 1]);
            };
            Func<string, bool> tooHeavy = priced => priced == null;

            var task = (Task)builderType.GetMethod("PriceInGroupsAsync").MakeGenericMethod(typeof(string))
                .Invoke(builder, new object[] { ids, priceGroup, tooHeavy });
            task.GetAwaiter().GetResult();
            var groups = (System.Collections.Generic.List<string>)task.GetType().GetProperty("Result").GetValue(task);

            CollectionAssert.AreEqual(new[] { 10, 5, 2, 2, 1, 1, 2, 2, 2 }, askedSizes);
            CollectionAssert.AreEqual(new[] { "id000..id001", "id002..id002", null, "id004..id005", "id006..id007", "id008..id009" }, groups,
                "the refused item stays as a group of its own, and the groups after it have 2 items again");
        }

        // One item the node still refuses cannot be halved. It stays, with the refusal on it, so
        // the confirmation warns about it.
        [Test]
        public void NftGroups_KeepASingleItemTheNodeRefuses()
        {
            var builderType = LoadedTypes.Find("Poltergeist.Wallet.WalletNftTransactionBuilder");
            var builder = Activator.CreateInstance(builderType);
            Func<System.Collections.Generic.IReadOnlyList<string>, Task<string>> priceGroup = group => Task.FromResult<string>(null);
            Func<string, bool> tooHeavy = priced => priced == null;

            var task = (Task)builderType.GetMethod("PriceInGroupsAsync").MakeGenericMethod(typeof(string))
                .Invoke(builder, new object[] { new[] { "a", "b", "c" }, priceGroup, tooHeavy });
            task.GetAwaiter().GetResult();
            var groups = (System.Collections.Generic.List<string>)task.GetType().GetProperty("Result").GetValue(task);

            Assert.AreEqual(3, groups.Count, "three items the node refuses end as three groups of one");
            Assert.IsTrue(groups.All(priced => priced == null));
        }

        // Tier-1 budgets the work and the events of a script as for one operation. A script of
        // several operations that no dry run priced is therefore sent with a ceiling that can be
        // below its bill, and the confirmation says so. A script of one operation is sent as
        // before, with "up to" and no warning.
        [Test]
        public void SendWarning_NamesABatchScriptTheNodeDidNotConfirm()
        {
            var (_, batch) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2, availableFuel: PayerBalance), operationCount: 5);
            var (_, single) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2, availableFuel: PayerBalance), operationCount: 1);
            var (_, confirmed) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(new System.Collections.Generic.List<ulong>()), availableFuel: PayerBalance), operationCount: 5);

            Assert.AreEqual("FeeNotConfirmed", WarningOf(batch));
            StringAssert.Contains("did not confirm the fee", DescribeSendWarning(batch));
            StringAssert.Contains(DomainSettings.FuelTokenSymbol, DescribeSendWarning(batch), "the warning names the most it can cost");

            Assert.AreEqual("None", WarningOf(single), "the SDK allowance was sized for one operation");
            Assert.IsNull(DescribeSendWarning(single));

            Assert.AreEqual("None", WarningOf(confirmed), "a batch the node priced needs no warning");
            Assert.IsNull(DescribeSendWarning(confirmed));
        }

        // A draft split into several transactions warns when one of its parts needs a warning.
        [Test]
        public void Aggregate_WarnsWhenOneOfItsPartsNeedsIt()
        {
            var (_, confirmed) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(new System.Collections.Generic.List<ulong>()), availableFuel: PayerBalance), operationCount: 50);
            var (_, unconfirmed) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2, availableFuel: PayerBalance), operationCount: 50);

            var total = AddUp(confirmed, unconfirmed);

            Assert.AreEqual("FeeNotConfirmed", WarningOf(total));
            Assert.IsFalse(Prop<bool>(total, "IsExact"));
        }

        // Each part of a split draft is warned about, or not, where it is priced. A part of one NFT
        // that went without a dry run needs no warning, because the SDK allowance covers one
        // operation. So a draft whose other parts the node priced is not warned about either. The
        // draft here is 101 NFTs: 50 and 50 the node priced, and the last one it did not answer for.
        [Test]
        public void Aggregate_APartOfOneNftWithoutAnAnswerAddsNoWarning()
        {
            var (_, first) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(new System.Collections.Generic.List<ulong>()), availableFuel: PayerBalance), operationCount: 50);
            var (_, second) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", CompletingNode(new System.Collections.Generic.List<ulong>()), availableFuel: PayerBalance), operationCount: 50);
            var (_, last) = BuildTransferScript(MakeEstimator(DefaultProvider(), "PGLTEST", NoTier2, availableFuel: PayerBalance), operationCount: 1);

            var total = AddUp(first, second, last);

            Assert.AreEqual("None", WarningOf(total));
            Assert.IsNull(DescribeSendWarning(total));
            Assert.IsFalse(Prop<bool>(total, "IsExact"), "the part without an answer is a bound, so the total is shown with \"up to\"");
        }

        // A draft can hold a part the node refused to estimate next to a part the node expects to
        // fail. The user has to read why the second one fails, so the more serious warning wins and
        // its reason is shown, whatever the order of the parts.
        [Test]
        public void Aggregate_ShowsTheReasonOfAPartTheNodeExpectsToFail()
        {
            var estimateType = LoadedTypes.Find("Poltergeist.Wallet.WalletFeeEstimate");
            var fromCeiling = estimateType.GetMethod("FromDeclaredScriptCeiling");
            var refused = estimateType.GetMethod("WithCannotEstimate").Invoke(fromCeiling.Invoke(null, new object[] { 5_000_000_000UL }), null);
            var failing = estimateType.GetMethod("WithAbort").Invoke(fromCeiling.Invoke(null, new object[] { 1_000_000_000UL }), new object[] { "not the owner" });

            var total = AddUp(refused, failing);

            Assert.AreEqual("ExpectedToFail", WarningOf(total));
            StringAssert.Contains("not the owner", DescribeSendWarning(total));
        }
    }
}
