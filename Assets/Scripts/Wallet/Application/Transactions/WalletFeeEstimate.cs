using System;
using System.Collections.Generic;
using System.Numerics;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Gas and storage numbers for one transaction, in the units the chain settles in.
    /// </summary>
    /// <remarks>
    /// Gas amounts are in kcal-base, and 1 KCAL is 1e10 of them. Storage amounts are in atoms of
    /// the data token, which is SOUL, and 1 SOUL is 1e8 of them. A ceiling sits above the bill only where the plan had to assume
    /// something about the chain. The chain returns whatever the settled bill does not use, so an
    /// offer above the bill costs nothing. It only locks that part of the balance for one block.
    /// An offer below the bill aborts the transaction, and the chain still bills the whole offer.
    /// The ceilings of a Carbon transaction come from Tier-1. When the node's Tier-2 dry-run was
    /// reachable, it sharpens the expected numbers (<see cref="IsExact"/>) and never those
    /// ceilings. The gas ceiling of a script the wallet builds comes from the node, see
    /// <see cref="WalletScriptFeeEstimator.BuildScriptWithGasAsync"/>.
    /// </remarks>
    public sealed class WalletFeeEstimate
    {
        /// <summary>Gas ceiling offered to the chain.</summary>
        /// <remarks>
        /// A Carbon transaction carries it in <c>TxMsg.maxGas</c>. A script transaction states it
        /// as the price times the limit in its <c>AllowGas</c> call, and the node works out the
        /// same field from those two numbers.
        /// </remarks>
        public ulong MaxGas { get; }

        /// <summary>Storage-escrow ceiling offered to the chain, in data-token atoms.</summary>
        /// <remarks>
        /// This means something only for a Carbon transaction. A script transaction sets no
        /// storage ceiling of its own, because the node leaves that field unlimited when it
        /// converts the transaction.
        /// </remarks>
        public ulong MaxData { get; }

        /// <summary>The bill the chain is expected to settle, in kcal-base.</summary>
        /// <remarks>
        /// This is the number to show the user. <see cref="MaxGas"/> is an offer and not a cost.
        /// Showing it as the fee would overstate what the transaction takes.
        /// Without Tier-2 the value of a script is an upper bound. Show it with "up to" in front.
        /// </remarks>
        public ulong ExpectedGasBill { get; }

        /// <summary>Refundable storage deposit the transaction is expected to escrow, in data-token atoms.</summary>
        /// <remarks>
        /// Tier-1 can only give an upper bound. It assumes the largest number of new rows, and the
        /// value then equals <see cref="MaxData"/>. The Tier-2 dry-run knows how many rows the
        /// transaction really creates against the chain as it is now.
        /// </remarks>
        public ulong ExpectedEscrowAtoms { get; }

        /// <summary>Storage deposit the transaction returns by deleting or shrinking rows, in data-token atoms.</summary>
        /// <remarks>Known only from the Tier-2 dry-run; zero otherwise.</remarks>
        public ulong ExpectedRefundAtoms { get; }

        /// <summary>
        /// True for a Carbon transaction, which carries <see cref="MaxData"/>. False for a VM
        /// script, which declares no storage ceiling.
        /// </summary>
        /// <remarks>
        /// The two pay the storage deposit at different moments. The chain takes the whole ceiling
        /// of a Carbon transaction before it runs, and returns what the settlement does not use.
        /// It takes nothing from a script in advance, and charges the net deposit when the script
        /// settles.
        /// </remarks>
        public bool DeclaresStorageCeiling { get; }

        /// <summary>
        /// The SOUL the payer has to hold for the storage deposit, in data-token atoms. Without it
        /// the node refuses the transaction.
        /// </summary>
        /// <remarks>
        /// For a Carbon transaction it is <see cref="MaxData"/>, even when the expected deposit is
        /// lower, because the chain takes the whole ceiling first. For a script it is the expected
        /// deposit minus the expected refund, because the chain nets the two when the script
        /// settles.
        /// </remarks>
        public ulong RequiredDepositAtoms { get; }

        /// <summary>
        /// True when the expected numbers say what the chain will settle. False when they are an
        /// upper bound and the real cost can come out below them. The screen writes "up to" in
        /// front of a bound.
        /// </summary>
        /// <remarks>
        /// Two things can set it. The first is the SDK planner. It prices the message a second
        /// time, and reads every fact the caller left unstated at its cheaper value. If both
        /// prices agree, the assumptions decided nothing and the plan says what will be settled.
        /// The second is the node's Tier-2 dry-run of this very envelope against the chain as it
        /// is now. That answer is exact to the atom.
        /// </remarks>
        public bool IsExact { get; }

        /// <summary>
        /// What the confirmation warns about before a transaction is sent. Every kind but
        /// <see cref="WarningKind.None"/> is shown with "Send anyway".
        /// </summary>
        /// <remarks>
        /// The kinds are declared from the least serious to the most serious. A draft split into
        /// several transactions shows the largest kind among its parts, see <see cref="Aggregate"/>.
        /// </remarks>
        public enum WarningKind
        {
            /// <summary>Nothing to warn about.</summary>
            None,

            /// <summary>
            /// A script of several operations that no dry run of the node priced. Tier-1 budgets the
            /// work and the events of a script as for one operation, so the ceiling of such a script
            /// can be below its bill.
            /// </summary>
            FeeNotConfirmed,

            /// <summary>
            /// The node refused to dry-run the script, because the script is above the node's work
            /// budget. The chain itself may still accept it. Nothing is known about its bill beyond
            /// the Tier-1 bound.
            /// </summary>
            CannotEstimate,

            /// <summary>
            /// The node's dry run expects the transaction to fail. <see cref="AbortReason"/> says why.
            /// </summary>
            ExpectedToFail
        }

        /// <summary>
        /// The warning of this transaction. It is decided where the transaction is priced, by the
        /// code that knows what the node answered.
        /// </summary>
        public WarningKind Warning { get; }

        /// <summary>
        /// True when the node refused to dry-run the script as too heavy. The NFT services split
        /// such a group into smaller ones, see <see cref="WalletNftTransactionBuilder.PriceInGroupsAsync{T}"/>.
        /// </summary>
        /// <remarks>
        /// Splitting is for a group the node could not run at all, because its script is above the
        /// node's work budget. A group the node ran fits that budget, whatever the verdict was.
        /// </remarks>
        public bool IsRefusedAsTooHeavy => Warning == WarningKind.CannotEstimate;

        /// <summary>
        /// The reason the node's dry run gave when <see cref="Warning"/> is
        /// <see cref="WarningKind.ExpectedToFail"/>. Null otherwise.
        /// </summary>
        /// <remarks>
        /// It is returned instead of thrown, because it is a warning and not a refusal. The dry run
        /// is made against the chain as it is now, and the chain moves on before the transaction is
        /// included. The user is shown the reason and the price of going on, and decides.
        /// </remarks>
        public string AbortReason { get; }

        // requiredDepositAtoms is passed only by Aggregate. Every other estimate works it out from
        // its own numbers.
        private WalletFeeEstimate(ulong maxGas, ulong maxData, ulong expectedGasBill,
            ulong expectedEscrowAtoms, ulong expectedRefundAtoms, bool isExact, WarningKind warning,
            string abortReason, bool declaresStorageCeiling, ulong? requiredDepositAtoms = null)
        {
            MaxGas = maxGas;
            MaxData = maxData;
            ExpectedGasBill = expectedGasBill;
            ExpectedEscrowAtoms = expectedEscrowAtoms;
            ExpectedRefundAtoms = expectedRefundAtoms;
            IsExact = isExact;
            Warning = warning;
            // A reason belongs to a predicted failure and to nothing else.
            AbortReason = warning == WarningKind.ExpectedToFail ? abortReason : null;
            DeclaresStorageCeiling = declaresStorageCeiling;
            RequiredDepositAtoms = requiredDepositAtoms
                ?? DepositTheChainTakes(declaresStorageCeiling, maxData, expectedEscrowAtoms, expectedRefundAtoms);
        }

        /// <summary>Returns the value of <see cref="RequiredDepositAtoms"/> for one transaction.</summary>
        private static ulong DepositTheChainTakes(bool declaresStorageCeiling, ulong maxData, ulong escrowAtoms, ulong refundAtoms)
        {
            // The chain reads a ceiling of ulong.MaxValue as no limit at all. It then takes nothing
            // in advance, the same as for a script.
            if (declaresStorageCeiling && maxData != ulong.MaxValue)
            {
                return maxData;
            }

            return escrowAtoms > refundAtoms ? escrowAtoms - refundAtoms : 0;
        }

        /// <summary>Returns the estimate an SDK fee plan gives, before any Tier-2 refinement.</summary>
        /// <remarks>
        /// The storage deposit shown is the ceiling. Tier-1 cannot know how many rows the
        /// transaction will really create, so it can only give an upper bound.
        /// <see cref="IsExact"/> carries the plan's own answer, so a bound is shown as a bound.
        /// </remarks>
        public static WalletFeeEstimate FromPlan(FeePlan plan)
        {
            if (plan == null)
            {
                throw new ArgumentNullException(nameof(plan));
            }

            return new WalletFeeEstimate(plan.MaxGas, plan.MaxData, plan.ExpectedGasBill, plan.MaxData, 0,
                isExact: plan.Exact, warning: WarningKind.None, abortReason: null, declaresStorageCeiling: true);
        }

        /// <summary>Returns the estimate of a VM script.</summary>
        /// <remarks>
        /// No formula says what a script will cost, so the chain can only budget it. These numbers
        /// are an upper bound and never a prediction. Only the node's Tier-2 dry-run can sharpen
        /// them.
        /// </remarks>
        public static WalletFeeEstimate FromScriptBudget(ulong maxGas, ulong maxData, ulong expectedGasBill)
        {
            return new WalletFeeEstimate(maxGas, maxData, expectedGasBill, maxData, 0, isExact: false,
                warning: WarningKind.None, abortReason: null, declaresStorageCeiling: false);
        }

        /// <summary>
        /// Returns the same ceilings with the exact numbers of a Tier-2 dry-run that completed. The
        /// node priced the transaction, so there is nothing to warn about.
        /// </summary>
        public WalletFeeEstimate WithExact(ulong gasBill, ulong escrowAtoms, ulong refundAtoms)
        {
            return new WalletFeeEstimate(MaxGas, MaxData, gasBill, escrowAtoms, refundAtoms, isExact: true,
                warning: WarningKind.None, abortReason: null, DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the same ceilings with a better expected bill, which is still not exact. It is
        /// used for a dapp transaction whose operation the planner knows. The ceilings stay the
        /// dapp's own, and the bill can be worked out without a network call.
        /// </summary>
        public WalletFeeEstimate WithExpectedBill(ulong gasBill)
        {
            return new WalletFeeEstimate(MaxGas, MaxData, gasBill, ExpectedEscrowAtoms, ExpectedRefundAtoms, isExact: false,
                Warning, AbortReason, DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns these ceilings with the expected numbers of <paramref name="refined"/>, its
        /// exactness and its abort verdict.
        /// </summary>
        /// <remarks>
        /// A script transaction declares its own gas ceiling, inside its AllowGas call. The ceiling
        /// therefore has to be known before the script is built, and it cannot change afterwards.
        /// The script is estimated a second time, on its final bytes. Those bytes are a few fewer
        /// than the bytes of the sizing probe. So the second estimate arrives at a slightly lower
        /// ceiling than the one the script already declares.
        /// The chain enforces what the script declares. Keeping the ceiling here, and taking the
        /// bill from the second pass, makes the offer the wallet checks against the balance equal
        /// to the offer the chain will require.
        /// </remarks>
        public WalletFeeEstimate WithRefinedNumbers(WalletFeeEstimate refined)
        {
            if (refined == null)
            {
                throw new ArgumentNullException(nameof(refined));
            }

            return new WalletFeeEstimate(MaxGas, MaxData, refined.ExpectedGasBill,
                refined.ExpectedEscrowAtoms, refined.ExpectedRefundAtoms, refined.IsExact, refined.Warning, refined.AbortReason,
                DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the same expected numbers with the two ceilings raised by
        /// <paramref name="percent"/>. Zero or less returns this estimate unchanged.
        /// </summary>
        /// <remarks>
        /// Only the offer moves. The expected bill and the expected deposit say what the chain is
        /// going to settle, and a larger offer does not change either of them.
        /// The user sets this margin, and it is zero by default. See
        /// <see cref="Settings.feeOfferMarginPercent"/> for why it exists and what it buys.
        /// </remarks>
        public WalletFeeEstimate WithOfferMargin(int percent)
        {
            if (percent <= 0)
            {
                return this;
            }

            return new WalletFeeEstimate(Raise(MaxGas, percent), Raise(MaxData, percent), ExpectedGasBill,
                ExpectedEscrowAtoms, ExpectedRefundAtoms, IsExact, Warning, AbortReason, DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the same numbers with <paramref name="maxGas"/> as the gas ceiling. A script
        /// whose ceiling the node recommended gets it this way, see
        /// <see cref="WalletScriptFeeEstimator.BuildScriptWithGasAsync"/>.
        /// </summary>
        public WalletFeeEstimate WithGasCeiling(ulong maxGas)
        {
            return new WalletFeeEstimate(maxGas, MaxData, ExpectedGasBill, ExpectedEscrowAtoms, ExpectedRefundAtoms,
                IsExact, Warning, AbortReason, DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the same ceilings with expected numbers that are an upper bound of the
        /// settlement and not exact. The node priced a copy of the script that is a few bytes
        /// longer than the one that will be sent, see
        /// <see cref="WalletScriptFeeEstimator.BuildScriptWithGasAsync"/>. The node priced it, so there
        /// is nothing to warn about.
        /// </summary>
        public WalletFeeEstimate WithUpperBound(ulong gasBill, ulong escrowAtoms, ulong refundAtoms)
        {
            return new WalletFeeEstimate(MaxGas, MaxData, gasBill, escrowAtoms, refundAtoms, isExact: false,
                warning: WarningKind.None, abortReason: null, DeclaresStorageCeiling);
        }

        // Adds the percentage. The arithmetic runs wide, because a ceiling near the top of its
        // range would otherwise wrap round to a tiny offer, and the chain would refuse the
        // transaction for an offer far below its bill.
        internal static ulong Raise(ulong value, int percent)
        {
            var raised = (BigInteger)value * (100 + percent) / 100;
            return raised > ulong.MaxValue ? ulong.MaxValue : (ulong)raised;
        }

        /// <summary>Returns the same numbers, marked with a Tier-2 abort verdict.</summary>
        public WalletFeeEstimate WithAbort(string reason)
        {
            return new WalletFeeEstimate(MaxGas, MaxData, ExpectedGasBill, ExpectedEscrowAtoms, ExpectedRefundAtoms, isExact: false,
                warning: WarningKind.ExpectedToFail,
                abortReason: string.IsNullOrEmpty(reason) ? "The transaction would fail on-chain." : reason,
                DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the same Tier-1 numbers, marked as a script the node refused to dry-run, see
        /// <see cref="WarningKind.CannotEstimate"/>.
        /// </summary>
        public WalletFeeEstimate WithCannotEstimate()
        {
            return new WalletFeeEstimate(MaxGas, MaxData, ExpectedGasBill, ExpectedEscrowAtoms, ExpectedRefundAtoms, isExact: false,
                warning: WarningKind.CannotEstimate, abortReason: null, DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the same Tier-1 numbers, marked as a script of several operations that no dry
        /// run of the node priced, see <see cref="WarningKind.FeeNotConfirmed"/>.
        /// </summary>
        public WalletFeeEstimate WithFeeNotConfirmed()
        {
            return new WalletFeeEstimate(MaxGas, MaxData, ExpectedGasBill, ExpectedEscrowAtoms, ExpectedRefundAtoms, IsExact,
                warning: WarningKind.FeeNotConfirmed, abortReason: null, DeclaresStorageCeiling);
        }

        /// <summary>
        /// Returns the estimate of a Carbon transaction built by a dapp, whose real cost the wallet
        /// cannot work out on its own. The ceilings the transaction declares become the quote, and
        /// it is shown with "up to" in front.
        /// A Carbon TxMsg has to carry maxGas and maxData, so this bound always exists. A Tier-2
        /// dry-run turns it into exact numbers where the node serves one.
        /// </summary>
        public static WalletFeeEstimate FromDeclaredCeilings(ulong maxGas, ulong maxData)
        {
            return new WalletFeeEstimate(maxGas, maxData, maxGas, maxData, 0, isExact: false,
                warning: WarningKind.None, abortReason: null, declaresStorageCeiling: true);
        }

        /// <summary>
        /// Returns the estimate of a VM script built by a dapp. The gas ceiling of its AllowGas
        /// call becomes the quote, shown with "up to" in front.
        /// A script declares no storage ceiling, because the node converts it with maxData left
        /// unlimited. Its storage deposit stays unknown until a Tier-2 dry-run gives it.
        /// </summary>
        public static WalletFeeEstimate FromDeclaredScriptCeiling(ulong maxGas)
        {
            return new WalletFeeEstimate(maxGas, 0, maxGas, 0, 0, isExact: false,
                warning: WarningKind.None, abortReason: null, declaresStorageCeiling: false);
        }

        /// <summary>
        /// Adds up the estimates of a draft that was split into several transactions, which happens
        /// when the user selects many NFTs at once. The result is the total the user approves and
        /// has to hold.
        /// </summary>
        /// <remarks>
        /// The amounts are summed. Each part was warned about, or not, where it was priced, and the
        /// total carries the most serious warning of its parts. A part of one NFT that went without
        /// a dry run therefore adds no warning to a draft whose other parts the node priced.
        /// </remarks>
        public static WalletFeeEstimate Aggregate(IReadOnlyCollection<WalletFeeEstimate> parts)
        {
            if (parts == null || parts.Count == 0)
            {
                throw new ArgumentException("At least one estimate is required.", nameof(parts));
            }

            ulong maxGas = 0, maxData = 0, bill = 0, escrow = 0, refund = 0, requiredDeposit = 0;
            var exact = true;
            var declaresStorageCeiling = true;
            var warning = WarningKind.None;
            string abortReason = null;
            foreach (var part in parts)
            {
                maxGas += part.MaxGas;
                maxData += part.MaxData;
                bill += part.ExpectedGasBill;
                escrow += part.ExpectedEscrowAtoms;
                refund += part.ExpectedRefundAtoms;
                requiredDeposit += part.RequiredDepositAtoms;
                exact &= part.IsExact;
                declaresStorageCeiling &= part.DeclaresStorageCeiling;
                if (part.Warning > warning)
                {
                    warning = part.Warning;
                }

                // The reason shown is the one of the first part the node expects to fail.
                abortReason ??= part.AbortReason;
            }

            // Each transaction of a split draft pays its own deposit when it settles. The first
            // part of a transfer can create the recipient's balance row, and the last part can
            // delete the sender's. The net of the sums would then hide what the first part needs.
            // So the whole needs the sum of what the parts need.
            return new WalletFeeEstimate(maxGas, maxData, bill, escrow, refund, exact, warning, abortReason,
                declaresStorageCeiling, requiredDeposit);
        }

        /// <summary>
        /// The expected bill as a KCAL amount, for display and for balance pre-checks.
        /// </summary>
        /// <remarks>
        /// KCAL has 10 decimals, and one kcal-base is 1e-10 KCAL. So kcal-base is exactly the
        /// smallest unit of the token. This only widens the number, and no conversion of decimals
        /// belongs here.
        /// </remarks>
        public BigInteger ExpectedGasBillAmount => ExpectedGasBill;

        /// <summary>The gas offer as a KCAL amount; what the payer must hold liquid for admission.</summary>
        public BigInteger MaxGasAmount => MaxGas;

        /// <summary>The escrow ceiling as a SOUL-atom amount; the payer must hold it liquid too.</summary>
        public BigInteger MaxDataAmount => MaxData;

        /// <summary>Price argument for a script transaction's <c>AllowGas</c> call.</summary>
        /// <remarks>
        /// The chain only ever checks the product of the two. It rejects a script whose
        /// <c>price * limit</c> does not equal the maxGas of the transaction. The RPC layer then
        /// rebuilds the gas event as price 1 over the whole maxGas, however the script split them.
        /// The split therefore carries no information, and reporting the whole ceiling as the
        /// limit matches what the chain itself will say the transaction offered.
        /// </remarks>
        public BigInteger ScriptGasPrice => BigInteger.One;

        /// <summary>Limit argument for a script transaction's <c>AllowGas</c> call.</summary>
        /// <remarks>See <see cref="ScriptGasPrice"/> for why the ceiling lands entirely here.</remarks>
        public BigInteger ScriptGasLimit => MaxGas;
    }
}
