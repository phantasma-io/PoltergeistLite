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
    }
}
