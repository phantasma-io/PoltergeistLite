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
        /// Checks the fuel balance against a priced transaction. Returns null when it is covered,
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
        /// </remarks>
        public string DescribeMissingFuel(WalletFeeEstimate estimate)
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

            // The Tier-2 dry-run already knows this transaction cannot go through against the
            // chain as it is now. Sending it would pay the gas it used up to the failure, for
            // nothing.
            if (estimate.AbortReason != null)
            {
                return $"This transaction is expected to fail on-chain and was not sent.\nReason: {estimate.AbortReason}";
            }

            var precision = accountManager.Settings.balanceDisplayPrecision;

            BigInteger requiredFuel = estimate.MaxGas;
            var availableFuel = state.GetAvailableAmount(DomainSettings.FuelTokenSymbol);
            if (availableFuel < requiredFuel)
            {
                var decimals = Tokens.GetTokenDecimals(DomainSettings.FuelTokenSymbol, PlatformKind.Phantasma);
                return $"Not enough {DomainSettings.FuelTokenSymbol} for this transaction.\n" +
                       $"It has to offer {WalletAmountFormatter.Format(requiredFuel, decimals, precision)} and the wallet holds {WalletAmountFormatter.Format(availableFuel, decimals, precision)}.";
            }

            // The chain takes the storage deposit from the SOUL balance when the transaction
            // creates rows that are paid for. Without that amount the transaction aborts while it
            // runs, and it still pays the gas.
            BigInteger requiredDeposit = estimate.ExpectedEscrowAtoms;
            if (requiredDeposit > 0)
            {
                var availableSoul = state.GetAvailableAmount(DomainSettings.StakingTokenSymbol);
                if (availableSoul < requiredDeposit)
                {
                    var soulDecimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, PlatformKind.Phantasma);
                    return $"Not enough {DomainSettings.StakingTokenSymbol} for the refundable storage deposit of this transaction.\n" +
                           $"It needs up to {WalletAmountFormatter.Format(requiredDeposit, soulDecimals, precision)} and the wallet holds {WalletAmountFormatter.Format(availableSoul, soulDecimals, precision)}.";
                }
            }

            return null;
        }
    }
}
