using System;
using System.Threading.Tasks;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.VM;
using Poltergeist;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds account administration transaction drafts (migration, name registration).
    /// </summary>
    public sealed class WalletAccountAdminService
    {
        private readonly Func<AccountManager> _accountProvider;
        // Refuses a draft whose gas offer the KCAL balance does not cover, as the transfer services
        // do. The chain holds the whole offer back before a script runs.
        private readonly WalletFeeRequirement _feeRequirement;

        public WalletAccountAdminService(Func<AccountManager> accountProvider, WalletFeeRequirement feeRequirement)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            _feeRequirement = feeRequirement ?? throw new ArgumentNullException(nameof(feeRequirement));
        }

        public async Task<WalletTransactionDraftResult> BuildMigrateDraftAsync(Address targetAddress)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return WalletTransactionDraftResult.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return WalletTransactionDraftResult.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return WalletTransactionDraftResult.Fail("Account state is unavailable.");
            }

            var source = Address.Parse(state.address);

            // Pricing the script needs a network call, and that call can fail. Both callers start
            // this as a task they do not wait for, and the only thing that handles a failure writes
            // to the log. An exception leaving this method would therefore leave the user in front
            // of an unchanged screen, right after confirming a transaction that was never built.
            try
            {
                var (script, fee) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                    accountManager.Settings.nexusName,
                    DomainSettings.RootChainName,
                    null,
                    source.GetPublicKey(),
                    (gasPrice, gasLimit) =>
                    {
                        var sb = new ScriptBuilder();
                        sb.AllowGas(source, Address.Null, gasPrice, gasLimit);
                        sb.CallContract("account", "Migrate", source, targetAddress);
                        sb.SpendGas(source);
                        return sb.EndScript();
                    });

                var fuelError = _feeRequirement.DescribeMissingFuel(fee);
                if (fuelError != null)
                {
                    return WalletTransactionDraftResult.Fail(fuelError);
                }

                var plan = WalletTransactionDraft.ForSingleScript("Migrate account", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
                return WalletTransactionDraftResult.CreateSuccess(plan);
            }
            catch (Exception e)
            {
                return WalletTransactionDraftResult.Fail($"Something went wrong while building transaction.\n{e.Message}");
            }
        }

        public async Task<WalletTransactionDraftResult> BuildRegisterNameDraftAsync(string name, string addressText)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return WalletTransactionDraftResult.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return WalletTransactionDraftResult.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return WalletTransactionDraftResult.Fail("Account state is unavailable.");
            }

            var source = Address.Parse(addressText);

            try
            {
                // Registering a name carries a policy fee of the chain. That fee is far larger than
                // the cost of the script itself, and it halves with every extra character, as
                // policyFeeRegisterName shifted right by the length minus one.
                // Pricing this as a plain script would leave the fee out of the number shown to the
                // user. Worse, it would leave it out of the AllowGas ceiling, and the transaction
                // could then not settle at all.
                var (script, fee) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                    accountManager.Settings.nexusName,
                    DomainSettings.RootChainName,
                    null,
                    source.GetPublicKey(),
                    (gasPrice, gasLimit) =>
                    {
                        var sb = new ScriptBuilder();
                        sb.AllowGas(source, Address.Null, gasPrice, gasLimit);
                        sb.CallContract("account", "RegisterName", source, name);
                        sb.SpendGas(source);
                        return sb.EndScript();
                    },
                    NativeFeeKind.RegisterName,
                    new NativeFeeParams { NameLength = name.Length });

                var fuelError = _feeRequirement.DescribeMissingFuel(fee);
                if (fuelError != null)
                {
                    return WalletTransactionDraftResult.Fail(fuelError);
                }

                var plan = WalletTransactionDraft.ForSingleScript($"Register address name\nName: {name}\nAddress: {addressText}?", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
                return WalletTransactionDraftResult.CreateSuccess(plan);
            }
            catch (Exception e)
            {
                return WalletTransactionDraftResult.Fail($"Something went wrong while building transaction.\n{e.Message}");
            }
        }
    }
}
