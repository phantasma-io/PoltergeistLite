using NUnit.Framework;
using PhantasmaPhoenix.Protocol;
using System;
using System.Linq;
using System.Numerics;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the SOUL the wallet requires for the storage deposit before it sends a transaction.
    /// The chain takes the whole storage ceiling of a Carbon transaction before it runs, and the
    /// net deposit of a VM script when the script settles. The wallet has to require the same
    /// amount. With less, the node refuses the transaction. With more, the wallet refuses a
    /// transaction the node would take.
    /// </summary>
    public class WalletDepositRequirementTests
    {
        // KCAL has 10 decimals and SOUL has 8. The tests state them, so no token list has to be
        // loaded.
        private const uint KcalDecimals = 10;
        private const uint SoulDecimals = 8;
        private const int DisplayPrecision = 4;

        // The price of one row on a chain that runs gas model v2. 200000 atoms print as 0.002.
        private const ulong RowPrice = 200_000;

        // More fuel than any case below needs, so only the deposit decides.
        private static readonly BigInteger PlentyOfFuel = BigInteger.Pow(10, 12);

        private static Type EstimateType => FindType("Poltergeist.Wallet.WalletFeeEstimate");
        private static Type RequirementType => FindType("Poltergeist.Wallet.WalletFeeRequirement");

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        /// <summary>
        /// Returns a Carbon transaction with the storage ceiling it declares and the numbers of a
        /// node's dry run.
        /// </summary>
        private static object CarbonEstimate(ulong maxData, ulong escrowAtoms, ulong refundAtoms)
        {
            var quote = EstimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { 1_000_000_000UL, maxData });
            return EstimateType.GetMethod("WithExact").Invoke(quote, new object[] { 50_000_000UL, escrowAtoms, refundAtoms });
        }

        /// <summary>Returns a VM script with the numbers of a node's dry run.</summary>
        private static object ScriptEstimate(ulong escrowAtoms, ulong refundAtoms)
        {
            // The budget a script is built with plays no part once the dry run gave its numbers.
            var budget = EstimateType.GetMethod("FromScriptBudget").Invoke(null, new object[] { 1_000_000_000UL, 10 * RowPrice, 50_000_000UL });
            return EstimateType.GetMethod("WithExact").Invoke(budget, new object[] { 50_000_000UL, escrowAtoms, refundAtoms });
        }

        /// <summary>Runs the wallet's balance rule for a wallet that holds the given liquid SOUL.</summary>
        private static string DescribeShortfall(object estimate, BigInteger availableDeposit)
        {
            Assert.NotNull(RequirementType, "Failed to resolve Poltergeist.Wallet.WalletFeeRequirement from Assembly-CSharp.");
            Func<string, uint> tokenDecimals = symbol =>
                symbol == DomainSettings.FuelTokenSymbol ? KcalDecimals : SoulDecimals;
            return (string)RequirementType.GetMethod("DescribeShortfall")
                .Invoke(null, new object[] { estimate, PlentyOfFuel, availableDeposit, tokenDecimals, DisplayPrecision, BigInteger.Zero });
        }

        // A token sent to someone who already holds it creates no row. The ceiling still allows
        // for one, and the chain takes the whole ceiling before the transaction runs. A wallet with
        // half of it has to be stopped, and told the amount the chain takes.
        [Test]
        public void Carbon_RequiresTheCeilingEvenWhenNoRowIsCreated()
        {
            var estimate = CarbonEstimate(maxData: RowPrice, escrowAtoms: 0, refundAtoms: 0);

            var shortfall = DescribeShortfall(estimate, RowPrice / 2);

            Assert.IsNotNull(shortfall, "the node refuses a wallet that holds less than the ceiling");
            StringAssert.Contains(DomainSettings.StakingTokenSymbol, shortfall);
            StringAssert.Contains("needs 0.002", shortfall, "the ceiling is what the chain takes, so it is the amount named");
            StringAssert.DoesNotContain("refundable", shortfall);
        }

        // A wallet that holds the whole ceiling can send.
        [Test]
        public void Carbon_IsCoveredByTheCeiling()
        {
            var estimate = CarbonEstimate(maxData: RowPrice, escrowAtoms: 0, refundAtoms: 0);

            Assert.IsNull(DescribeShortfall(estimate, RowPrice));
        }

        // The fee offer margin raises the ceiling the transaction declares, and the chain takes the
        // raised ceiling. Two rows raised by half are three rows.
        [Test]
        public void Carbon_RequiresTheCeilingRaisedByTheOfferMargin()
        {
            var estimate = CarbonEstimate(maxData: 2 * RowPrice, escrowAtoms: 2 * RowPrice, refundAtoms: 0);
            var raised = EstimateType.GetMethod("WithOfferMargin").Invoke(estimate, new object[] { 50 });

            Assert.IsNotNull(DescribeShortfall(raised, 2 * RowPrice), "the margin is part of what the chain takes");
            Assert.IsNull(DescribeShortfall(raised, 3 * RowPrice));
        }

        // A script that moves rows paid at the current price gets back what the new rows cost. The
        // chain nets the two when the script settles, so the script needs no SOUL at all.
        [Test]
        public void Script_NeedsNoSoulWhenItsRowsCancelOut()
        {
            var estimate = ScriptEstimate(escrowAtoms: 3 * RowPrice, refundAtoms: 3 * RowPrice);

            Assert.IsNull(DescribeShortfall(estimate, 0));
        }

        // A script that creates three rows and deletes one needs two rows' worth of SOUL, and not
        // one atom less.
        [Test]
        public void Script_RequiresTheNetDeposit()
        {
            var estimate = ScriptEstimate(escrowAtoms: 3 * RowPrice, refundAtoms: RowPrice);

            Assert.IsNotNull(DescribeShortfall(estimate, 2 * RowPrice - 1));
            Assert.IsNull(DescribeShortfall(estimate, 2 * RowPrice));
        }

        // A transfer split into two scripts. The first one creates the recipient's balance row,
        // and the last one deletes the sender's. Each script pays when it settles, so the first
        // one needs its row, although the two together net to zero.
        [Test]
        public void SplitDraft_RequiresWhatEachPartPays()
        {
            var first = ScriptEstimate(escrowAtoms: 3 * RowPrice, refundAtoms: 2 * RowPrice);
            var last = ScriptEstimate(escrowAtoms: 2 * RowPrice, refundAtoms: 3 * RowPrice);
            var parts = Array.CreateInstance(EstimateType, 2);
            parts.SetValue(first, 0);
            parts.SetValue(last, 1);
            var whole = EstimateType.GetMethod("Aggregate").Invoke(null, new object[] { parts });

            var shortfall = DescribeShortfall(whole, 0);

            Assert.IsNotNull(shortfall, "the first part cannot settle without its row");
            StringAssert.Contains("needs 0.002", shortfall, "one row is what the first part needs");
        }
    }
}
