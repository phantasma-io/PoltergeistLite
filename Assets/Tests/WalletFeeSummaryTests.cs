using NUnit.Framework;
using System;
using System.Linq;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the price lines the confirmation shows in a block of their own under the text: the
    /// fee, and the storage deposit when there is one. A transaction the wallet could not price
    /// says so in place of a number.
    /// </summary>
    public class WalletFeeSummaryTests
    {
        // KCAL has 10 decimals and SOUL has 8. The tests state them, so no token list has to be
        // loaded.
        private const uint KcalDecimals = 10;
        private const uint SoulDecimals = 8;

        // 50000000 kcal-base print as 0.005 KCAL, and 400000 SOUL atoms print as 0.004 SOUL.
        private const ulong Bill = 50_000_000;
        private const ulong TwoRows = 400_000;

        private static Type EstimateType => FindType("Poltergeist.Wallet.WalletFeeEstimate");
        private static Type OrchestratorType => FindType("Poltergeist.Wallet.WalletTransactionOrchestrator");

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        /// <summary>Returns a Carbon transaction with the numbers of a node's dry run.</summary>
        private static object DryRunEstimate(ulong escrowAtoms)
        {
            var quote = EstimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { 1_000_000_000UL, TwoRows });
            return EstimateType.GetMethod("WithExact").Invoke(quote, new object[] { Bill, escrowAtoms, 0UL });
        }

        private static string DescribeFeeSummary(object estimate)
        {
            Assert.NotNull(OrchestratorType, "Failed to resolve Poltergeist.Wallet.WalletTransactionOrchestrator from Assembly-CSharp.");
            return (string)OrchestratorType.GetMethod("DescribeFeeSummary")
                .Invoke(null, new object[] { estimate, KcalDecimals, SoulDecimals });
        }

        // A transaction that writes new rows costs a fee and puts down a deposit. Both lines are
        // in the block, the fee first.
        [Test]
        public void DescribeFeeSummary_ShowsTheFeeAndTheDeposit()
        {
            Assert.AreEqual("Fee: 0.005 KCAL\nStorage deposit: 0.004 SOUL", DescribeFeeSummary(DryRunEstimate(TwoRows)));
        }

        // A transaction that writes no row costs the fee alone.
        [Test]
        public void DescribeFeeSummary_ShowsTheFeeAloneWithoutADeposit()
        {
            Assert.AreEqual("Fee: 0.005 KCAL", DescribeFeeSummary(DryRunEstimate(0)));
        }

        // Without the node's dry run the bill of a dapp transaction is the ceiling it declares,
        // which is an upper bound. The line says so.
        [Test]
        public void DescribeFeeSummary_MarksABoundWithUpTo()
        {
            var quote = EstimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { Bill, 0UL });

            Assert.AreEqual("Fee: up to 0.005 KCAL", DescribeFeeSummary(quote));
        }

        // A dapp transaction the wallet could not read has no price at all. The block says so, and
        // no number is invented.
        [Test]
        public void DescribeFeeSummary_SaysSoWhenThereIsNoPrice()
        {
            Assert.AreEqual("Fee: unknown (this transaction could not be priced).", DescribeFeeSummary(null));
        }
    }
}
