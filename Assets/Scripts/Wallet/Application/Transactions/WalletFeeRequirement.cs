using System;
using System.Numerics;
using PhantasmaPhoenix.Protocol;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Checks that the wallet holds enough to pay for a transaction. It knows nothing about the
    /// screens, so any of them can use it.
    /// </summary>
    public sealed class WalletFeeRequirement
    {
        private readonly Func<AccountManager> _accountProvider;

        public WalletFeeRequirement(Func<AccountManager> accountProvider)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
        }

        public void EnsureKcal(BigInteger minAmount, Action<PromptResult, string> callback)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                callback?.Invoke(PromptResult.Failure, "Account manager is not available yet.");
                return;
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                callback?.Invoke(PromptResult.Success, null);
                return;
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                callback?.Invoke(PromptResult.Failure, "Account state is unavailable.");
                return;
            }

            var feeBalance = state.GetAvailableAmount(DomainSettings.FuelTokenSymbol);
            callback?.Invoke(feeBalance >= minAmount ? PromptResult.Success : PromptResult.Failure, feeBalance >= minAmount ? null : "KCAL is required to make transactions!");
        }

        /// <summary>
        /// Checks the balances against a priced transaction. Returns null when it is covered,
        /// and a user-facing message when it is not.
        /// </summary>
        /// <remarks>
        /// The check uses the gas OFFER, not the expected bill. The chain requires the payer to
        /// cover the whole ceiling the transaction declares, and the node refuses it otherwise. It
        /// returns whatever the settled bill does not use.
        /// A check against the expected bill would let a transaction through that the node then
        /// refuses, for a reason the wallet already had the numbers to see.
        /// This replaces the flat threshold of 0.1 KCAL, which was wrong in both directions. It
        /// blocked transfers that cost a tiny fraction of it. It also let through calls carrying a
        /// policy fee of the chain that is many times larger.
        /// The verdict of the Tier-2 dry-run is not read here. A verdict is a warning and the user
        /// decides on it, so it is handled where the transaction is confirmed. See
        /// <see cref="WalletTransactionOrchestrator"/>.
        /// </remarks>
        /// <param name="estimate">The priced transaction.</param>
        /// <param name="fuelMoved">
        /// The KCAL the transaction itself takes from the balance that pays the gas: the amount of a
        /// KCAL transfer or burn. Zero for every other transaction, and for a script that moves
        /// whatever is left after the gas.
        /// </param>
        public string DescribeMissingFuel(WalletFeeEstimate estimate, BigInteger fuelMoved = default)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return "Account manager is not available yet.";
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return null;
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return "Account state is unavailable.";
            }

            var shortfall = DescribeShortfall(estimate,
                state.GetAvailableAmount(DomainSettings.FuelTokenSymbol),
                state.GetAvailableAmount(DomainSettings.StakingTokenSymbol),
                symbol => Tokens.GetTokenDecimals(symbol, PlatformKind.Phantasma),
                accountManager.Settings.balanceDisplayPrecision,
                fuelMoved);

            // A margin the user set is part of the offer, so it is part of what they have to hold.
            // Without this line the wallet would refuse a transaction the plan alone covers, and
            // the reason would be a setting they may not remember.
            var margin = accountManager.Settings.feeOfferMarginPercent;
            if (shortfall != null && margin > 0)
            {
                shortfall += $"\nThe fee offer margin of {margin}% in the Advanced settings is part of that offer.";
            }

            return shortfall;
        }

        /// <summary>
        /// Compares a priced transaction with the two balances that pay for it. Returns null when
        /// both cover it, and the message for the user when one of them does not.
        /// </summary>
        /// <remarks>
        /// The balances are passed in, because this rule is the same wherever they come from. It
        /// holds whatever the Tier-2 dry-run said about the transaction.
        /// A KCAL transfer or burn takes its amount from the balance that also pays the gas. The
        /// chain holds the whole gas offer back before the transaction runs, so the amount has to
        /// fit into what is left. Otherwise the transaction fails, and its work is billed.
        /// </remarks>
        /// <param name="availableFuel">Liquid fuel-token balance of the payer.</param>
        /// <param name="availableDeposit">Liquid staking-token balance of the payer, which pays the storage deposit.</param>
        /// <param name="tokenDecimals">Returns the number of decimals of a token symbol. It is
        /// asked only for a token that the message names.</param>
        /// <param name="precision">Number of decimal places the wallet shows.</param>
        /// <param name="fuelMoved">The KCAL the transaction itself moves, see <see cref="DescribeMissingFuel"/>.</param>
        public static string DescribeShortfall(WalletFeeEstimate estimate, BigInteger availableFuel,
            BigInteger availableDeposit, Func<string, uint> tokenDecimals, int precision, BigInteger fuelMoved)
        {
            BigInteger requiredFuel = estimate.MaxGas + fuelMoved;
            if (availableFuel < requiredFuel)
            {
                var decimals = tokenDecimals(DomainSettings.FuelTokenSymbol);
                if (fuelMoved > 0)
                {
                    return $"Not enough {DomainSettings.FuelTokenSymbol} for this transaction.\n" +
                           $"It needs {WalletAmountFormatter.Format(requiredFuel, decimals, precision)}: the fee offer of {WalletAmountFormatter.Format(estimate.MaxGas, decimals, precision)} and the {WalletAmountFormatter.Format(fuelMoved, decimals, precision)} it moves. " +
                           $"The wallet holds {WalletAmountFormatter.Format(availableFuel, decimals, precision)}.";
                }

                return $"Not enough {DomainSettings.FuelTokenSymbol} for this transaction.\n" +
                       $"It has to offer {WalletAmountFormatter.Format(requiredFuel, decimals, precision)} and the wallet holds {WalletAmountFormatter.Format(availableFuel, decimals, precision)}.";
            }

            // The chain takes the storage deposit from the liquid SOUL balance. It takes the whole
            // ceiling of a Carbon transaction before the transaction runs, and the net deposit of a
            // script when the script settles. RequiredDepositAtoms is the amount for the kind of
            // transaction at hand. The expected deposit alone is lower than the ceiling whenever a
            // transaction creates fewer rows than the planner allowed for.
            BigInteger requiredDeposit = estimate.RequiredDepositAtoms;
            if (requiredDeposit > 0 && availableDeposit < requiredDeposit)
            {
                var soulDecimals = tokenDecimals(DomainSettings.StakingTokenSymbol);
                // The ceiling of a Carbon transaction is exactly what the chain takes. Only a
                // script priced without the node's dry run gives a bound here.
                var qualifier = estimate.DeclaresStorageCeiling || estimate.IsExact ? string.Empty : "up to ";
                return $"Not enough {DomainSettings.StakingTokenSymbol} for the storage deposit of this transaction.\n" +
                       $"It needs {qualifier}{WalletAmountFormatter.Format(requiredDeposit, soulDecimals, precision)} and the wallet holds {WalletAmountFormatter.Format(availableDeposit, soulDecimals, precision)}.";
            }

            return null;
        }
    }
}
