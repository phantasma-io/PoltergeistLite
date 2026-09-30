using NUnit.Framework;
using System;
using System.Linq;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the line the confirmation shows for the storage deposit of a transaction.
    /// The chain settles the deposit as one change of the payer's SOUL balance: the new rows at the
    /// current price, minus what the deleted rows paid. The line shows that one change. No line is
    /// shown when the change prints as zero.
    /// </summary>
    public class WalletStorageDepositLineTests
    {
        // SOUL has 8 decimals. The test states it, so no token list has to be loaded.
        private const uint SoulDecimals = 8;

        // The price of one row on a chain that runs gas model v2, and the frozen price that a row
        // written before gas model v2 gives back.
        private const ulong RowPrice = 200_000;
        private const ulong OldRowPrice = 2;

        private static Type EstimateType => FindType("Poltergeist.Wallet.WalletFeeEstimate");
        private static Type OrchestratorType => FindType("Poltergeist.Wallet.WalletTransactionOrchestrator");

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        /// <summary>Returns an estimate that carries the numbers of a node's dry run.</summary>
        private static object DryRunEstimate(ulong escrowAtoms, ulong refundAtoms)
        {
            // The ceilings and the bill play no part in the line.
            var quote = EstimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { 1_000_000_000UL, 100_000_000UL });
            return EstimateType.GetMethod("WithExact").Invoke(quote, new object[] { 50_000_000UL, escrowAtoms, refundAtoms });
        }

        private static string DescribeStorageDeposit(object estimate)
        {
            Assert.NotNull(OrchestratorType, "Failed to resolve Poltergeist.Wallet.WalletTransactionOrchestrator from Assembly-CSharp.");
            return (string)OrchestratorType.GetMethod("DescribeStorageDeposit")
                .Invoke(null, new object[] { estimate, SoulDecimals });
        }

        // Three rows are created and one row paid at the current price is deleted. The payer's
        // balance moves by two rows, and that is the one number shown.
        [Test]
        public void DescribeStorageDeposit_ShowsTheDifferenceOfCreatedAndDeletedRows()
        {
            var line = DescribeStorageDeposit(DryRunEstimate(3 * RowPrice, RowPrice));

            Assert.AreEqual("Storage deposit: 0.004 SOUL", line);
        }

        // Three NFTs written before gas model v2 move to another address. Their old rows give back
        // the old price, which prints as 0. The payer sees one line for what he leaves with the
        // chain, and no line that says 0 came back.
        [Test]
        public void DescribeStorageDeposit_ShowsOneLineForATransferOfOldRows()
        {
            var line = DescribeStorageDeposit(DryRunEstimate(3 * RowPrice, 3 * OldRowPrice));

            StringAssert.StartsWith("Storage deposit: ", line);
            StringAssert.DoesNotContain("\n", line);
            StringAssert.DoesNotContain("returned", line);
        }

        // NFTs whose rows were paid at the current price move to another address. The old rows give
        // back what the new rows cost, the balance does not move, and no line is shown.
        [Test]
        public void DescribeStorageDeposit_ShowsNothingWhenTheRowsCancelOut()
        {
            Assert.IsNull(DescribeStorageDeposit(DryRunEstimate(3 * RowPrice, 3 * RowPrice)));
        }

        // A burn deletes two rows paid at the current price and creates none. The SOUL comes back
        // to the payer, and the line says how much.
        [Test]
        public void DescribeStorageDeposit_ShowsWhatComesBack()
        {
            var line = DescribeStorageDeposit(DryRunEstimate(0, 2 * RowPrice));

            Assert.AreEqual("Storage deposit returned: 0.004 SOUL", line);
        }

        // A burn of an NFT written before gas model v2 gives back a few atoms, which print as 0.
        // A line that says 0 tells the user nothing, so none is shown.
        [Test]
        public void DescribeStorageDeposit_ShowsNothingForAnAmountThatPrintsAsZero()
        {
            Assert.IsNull(DescribeStorageDeposit(DryRunEstimate(0, 4 * OldRowPrice)));
        }

        // Without the node's dry run the deposit is the ceiling the transaction declares, which is
        // an upper bound. The line says so.
        [Test]
        public void DescribeStorageDeposit_MarksABoundWithUpTo()
        {
            var quote = EstimateType.GetMethod("FromDeclaredCeilings").Invoke(null, new object[] { 1_000_000_000UL, 2 * RowPrice });

            Assert.AreEqual("Storage deposit: up to 0.004 SOUL", DescribeStorageDeposit(quote));
        }
    }
}
