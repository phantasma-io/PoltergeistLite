using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.VM;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds staking/claiming transaction drafts so UI layers stay thin.
    /// </summary>
    public sealed class WalletStakeService
    {
        private readonly Func<AccountManager> _accountProvider;
        // Refuses a draft whose gas offer the KCAL balance does not cover, as the transfer services
        // do. The chain holds the whole offer back before a script runs.
        private readonly WalletFeeRequirement _feeRequirement;
        // The chain refuses to unstake a stake younger than 60 seconds. The SOUL token sets that lock
        // in its metadata, `_sl`, in milliseconds. The stake dialog names this number too.
        public const uint UnstakeCooldownSeconds = 60;

        public WalletStakeService(Func<AccountManager> accountProvider, WalletFeeRequirement feeRequirement)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            _feeRequirement = feeRequirement ?? throw new ArgumentNullException(nameof(feeRequirement));
        }

        public ValidationResult GetUnstakeAvailability()
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return ValidationResult.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return ValidationResult.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return ValidationResult.Fail("Account state is unavailable.");
            }

            var canUnstake = (Timestamp.Now - state.stakeTime) >= UnstakeCooldownSeconds;
            if (!canUnstake)
            {
                return ValidationResult.Fail($"You can unstake only after {UnstakeCooldownSeconds} seconds from staking.");
            }

            return ValidationResult.Ok();
        }

        public ValidationResult<string> BuildUnstakeMessage(BigInteger requestedAmount)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return ValidationResult<string>.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return ValidationResult<string>.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return ValidationResult<string>.Fail("Account state is unavailable.");
            }

            var availability = GetUnstakeAvailability();
            if (!availability.Success)
            {
                return ValidationResult<string>.Fail(availability.Error);
            }

            var stakingBalance = state.balances?.FirstOrDefault(x => string.Equals(x.Symbol, DomainSettings.StakingTokenSymbol, StringComparison.OrdinalIgnoreCase));
            var stakedAmount = stakingBalance?.Staked ?? BigInteger.Zero;
            if (stakingBalance == null || stakedAmount <= 0)
            {
                return ValidationResult<string>.Fail("No SOUL is currently staked.");
            }

            if (requestedAmount <= 0 || requestedAmount > stakedAmount)
            {
                return ValidationResult<string>.Fail("Invalid unstake amount.");
            }

            var kcalBalance = state.balances?.FirstOrDefault(s => s.Symbol == DomainSettings.FuelTokenSymbol);
            var kcalClaimable = kcalBalance?.Claimable ?? BigInteger.Zero;
            var soulDecimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);
            var kcalDecimals = Tokens.GetTokenDecimals(DomainSettings.FuelTokenSymbol, accountManager.CurrentPlatform);

            var message = $"Do you want to unstake {WalletAmountFormatter.Format(requestedAmount, soulDecimals)} SOUL?";

            if (kcalClaimable > 0)
            {
                message += $"\n\nAll unclaimed KCAL will be claimed: {WalletAmountFormatter.Format(kcalClaimable, kcalDecimals)} KCAL.";
            }

            var nameRegistered = !string.Equals(state.name, ValidationUtils.ANONYMOUS_NAME, StringComparison.OrdinalIgnoreCase);
            var twoSoul = WalletAmountParser.Parse("2", soulDecimals);
            if (requestedAmount > stakedAmount - twoSoul && nameRegistered)
            {
                message += "\n\nYour account will also lose the current registered name.\nKeep 2 SOUL staked if you want to keep your registered name.";
            }

            return ValidationResult<string>.Ok(message, message);
        }

        public ValidationResult<string> BuildClaimKcalMessage(BigInteger claimableAmount)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return ValidationResult<string>.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return ValidationResult<string>.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            if (claimableAmount <= 0)
            {
                return ValidationResult<string>.Fail("No KCAL available to claim.");
            }

            var decimals = Tokens.GetTokenDecimals(DomainSettings.FuelTokenSymbol, accountManager.CurrentPlatform);
            var message = $"Do you want to claim KCAL?\nThere is {WalletAmountFormatter.Format(claimableAmount, decimals)} KCAL available.\n\nPlease note, after claiming KCAL you won't be able to unstake SOUL for next 24 hours.";
            return ValidationResult<string>.Ok(message, message);
        }

        /// <summary>
        /// Returns the largest amount of SOUL the current account can stake, in atoms, see
        /// <see cref="MaxStakeFor"/>.
        /// </summary>
        public async Task<BigInteger> GetMaxStakeAsync()
        {
            var accountManager = _accountProvider();
            var state = accountManager?.CurrentState;
            if (state == null || accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return BigInteger.Zero;
            }

            var soul = state.balances?.FirstOrDefault(x => string.Equals(x.Symbol, DomainSettings.StakingTokenSymbol, StringComparison.OrdinalIgnoreCase));
            if (soul == null)
            {
                return BigInteger.Zero;
            }

            var soulDecimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);
            var soulMasterThreshold = WalletAmountParser.FromDecimal(AccountManager.SoulMasterStakeAmount, soulDecimals);
            var gasConfig = await accountManager.GasConfigProvider.GetAsync();
            return MaxStakeFor(soul.Available, soul.Staked, soulMasterThreshold, gasConfig.Config.dataEscrowPerRow);
        }

        /// <summary>
        /// Returns the largest stake that leaves enough SOUL for the storage deposit of that stake.
        /// </summary>
        /// <remarks>
        /// A stake can make the chain create one paid storage row: the row that marks the account as
        /// a Soul Master. The chain creates it only when a stake raises the staked amount from below
        /// the Soul Master threshold to the threshold or above. The staked amount itself is kept in a
        /// balance row of SOUL. The chain stores such rows for free.
        /// The deposit comes from the SOUL that is not staked. "Max" therefore keeps the deposit of
        /// one row in one case only: the staked amount is below the threshold, and the staked amount
        /// plus all available SOUL reaches it. If the stake without that deposit stays below the
        /// threshold, the chain creates no row, and the deposit stays available. In every other case
        /// "Max" is all available SOUL.
        /// The row may still exist from an earlier stake. Then the chain takes no deposit, and the
        /// kept SOUL stays available. The node is not asked here, because the confirmation already
        /// prices the stake.
        /// </remarks>
        internal static BigInteger MaxStakeFor(BigInteger available, BigInteger staked, BigInteger soulMasterThreshold, ulong depositPerRow)
        {
            var becomesSoulMaster = staked < soulMasterThreshold && staked + available >= soulMasterThreshold;
            if (!becomesSoulMaster)
            {
                return available;
            }

            return available > depositPerRow ? available - depositPerRow : BigInteger.Zero;
        }

        public async Task<WalletTransactionDraftResult> BuildStakeDraftAsync(BigInteger requestedAmount)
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

            var balance = state.balances?.FirstOrDefault(x => string.Equals(x.Symbol, DomainSettings.StakingTokenSymbol, StringComparison.OrdinalIgnoreCase));
            if (balance == null)
            {
                return WalletTransactionDraftResult.Fail("SOUL balance is not available.");
            }

            var available = balance.Available;
            var amount = requestedAmount;
            if (amount > available && !(accountManager.Settings.devMode && accountManager.Settings.devMode_NoValidation))
            {
                amount = available;
            }

            if (amount <= 0)
            {
                if (accountManager.Settings.devMode && accountManager.Settings.devMode_NoValidation && requestedAmount > 0)
                {
                    amount = requestedAmount;
                }
                else
                {
                    return WalletTransactionDraftResult.Fail("Not enough SOUL to stake.");
                }
            }

            var address = Address.Parse(state.address);
            var decimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);

            var (script, fee) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                accountManager.Settings.nexusName,
                DomainSettings.RootChainName,
                null,
                address.GetPublicKey(),
                (gasPrice, gasLimit) =>
                {
                    var sb = new ScriptBuilder();
                    sb.AllowGas(address, Address.Null, gasPrice, gasLimit);
                    sb.CallContract("stake", "Stake", address, amount);
                    sb.SpendGas(address);
                    return sb.EndScript();
                });

            var fuelError = _feeRequirement.DescribeMissingFuel(fee);
            if (fuelError != null)
            {
                return WalletTransactionDraftResult.Fail(fuelError);
            }

            var plan = WalletTransactionDraft.ForSingleScript($"Stake {WalletAmountFormatter.Format(amount, decimals, accountManager.Settings.balanceDisplayPrecision)} SOUL", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
            return WalletTransactionDraftResult.CreateSuccess(plan, amount);
        }

        public async Task<WalletTransactionDraftResult> BuildUnstakeDraftAsync(BigInteger amount)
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

            var decimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);
            var address = Address.Parse(state.address);

            var (script, fee) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                accountManager.Settings.nexusName,
                DomainSettings.RootChainName,
                null,
                address.GetPublicKey(),
                (gasPrice, gasLimit) =>
                {
                    var sb = new ScriptBuilder();
                    sb.AllowGas(address, Address.Null, gasPrice, gasLimit);
                    sb.CallContract("stake", "Unstake", address, amount);
                    sb.SpendGas(address);
                    return sb.EndScript();
                });

            var fuelError = _feeRequirement.DescribeMissingFuel(fee);
            if (fuelError != null)
            {
                return WalletTransactionDraftResult.Fail(fuelError);
            }

            var plan = WalletTransactionDraft.ForSingleScript($"Unstake {WalletAmountFormatter.Format(amount, decimals, accountManager.Settings.balanceDisplayPrecision)} SOUL", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
            return WalletTransactionDraftResult.CreateSuccess(plan, amount);
        }

        public async Task<WalletTransactionDraftResult> BuildClaimKcalDraftAsync(BigInteger claimableAmount)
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

            var address = Address.Parse(state.address);
            var (script, fee) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                accountManager.Settings.nexusName,
                DomainSettings.RootChainName,
                null,
                address.GetPublicKey(),
                (gasPrice, gasLimit) =>
                {
                    var sb = new ScriptBuilder();
                    sb.AllowGas(address, Address.Null, gasPrice, gasLimit);
                    sb.CallContract("stake", "Claim", address, address);
                    sb.SpendGas(address);
                    return sb.EndScript();
                });

            var fuelError = _feeRequirement.DescribeMissingFuel(fee);
            if (fuelError != null)
            {
                return WalletTransactionDraftResult.Fail(fuelError);
            }

            var decimals = Tokens.GetTokenDecimals("KCAL", accountManager.CurrentPlatform);
            var plan = WalletTransactionDraft.ForSingleScript($"Claim {WalletAmountFormatter.Format(claimableAmount, decimals, accountManager.Settings.balanceDisplayPrecision)} {DomainSettings.FuelTokenSymbol}", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
            return WalletTransactionDraftResult.CreateSuccess(plan, claimableAmount);
        }

        public async Task<WalletTransactionDraftResult> BuildClaimSmRewardDraftAsync()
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

            var address = Address.Parse(state.address);

            var (script, fee) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                accountManager.Settings.nexusName,
                DomainSettings.RootChainName,
                null,
                address.GetPublicKey(),
                (gasPrice, gasLimit) =>
                {
                    var sb = new ScriptBuilder();
                    sb.AllowGas(address, Address.Null, gasPrice, gasLimit);
                    sb.CallContract("stake", "MasterClaim", address);
                    sb.SpendGas(address);
                    return sb.EndScript();
                });

            var fuelError = _feeRequirement.DescribeMissingFuel(fee);
            if (fuelError != null)
            {
                return WalletTransactionDraftResult.Fail(fuelError);
            }

            var plan = WalletTransactionDraft.ForSingleScript("Claim SM reward", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
            return WalletTransactionDraftResult.CreateSuccess(plan);
        }
    }
}
