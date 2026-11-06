using System;
using System.Numerics;
using System.Threading.Tasks;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.VM;
using PhantasmaPhoenix.Unity.Core.Logging;
using Poltergeist;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds fungible transfer drafts so UI layers stay thin.
    /// </summary>
    public sealed class WalletTransferService
    {
        private readonly Func<AccountManager> _accountProvider;
        private readonly WalletFeeRequirement _feeRequirement;

        public WalletTransferService(Func<AccountManager> accountProvider, WalletFeeRequirement feeRequirement)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            _feeRequirement = feeRequirement ?? throw new ArgumentNullException(nameof(feeRequirement));
        }

        /// <summary>
        /// Returns true if a native transfer can carry <paramref name="amount"/>.
        /// </summary>
        /// <remarks>
        /// A native transfer holds the amount in a 64-bit field, and the chain reads that field as
        /// a signed number. It refuses 2^63 atoms or more, after the gas of the transfer is charged.
        /// For a token with 18 decimals that is 9.2234 tokens. A larger amount goes as a VM script,
        /// which the chain accepts for any amount.
        /// </remarks>
        internal static bool FitsNativeTransfer(BigInteger amount)
        {
            return amount > 0 && amount <= long.MaxValue;
        }

        public ValidationResult<BigInteger, BigInteger> GetFungibleAvailability(string symbol)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return ValidationResult<BigInteger, BigInteger>.Fail("Account manager is not available yet.");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return ValidationResult<BigInteger, BigInteger>.Fail("Account state is unavailable.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return ValidationResult<BigInteger, BigInteger>.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var decimals = Tokens.GetTokenDecimals(symbol, accountManager.CurrentPlatform);
            var minAmount = ComputeMinAmount(decimals, accountManager.Settings.balanceDisplayPrecision);
            var available = state.GetAvailableAmount(symbol);
            if (available < minAmount && !(accountManager.Settings.devMode && accountManager.Settings.devMode_NoValidation))
            {
                return ValidationResult<BigInteger, BigInteger>.Fail($"Not enough {symbol}.");
            }

            return ValidationResult<BigInteger, BigInteger>.Ok(minAmount, available);
        }

        public async Task<WalletTransactionDraftResult> BuildFungibleTransferDraftAsync(string symbol, BigInteger requestedAmount, string destinationText)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return WalletTransactionDraftResult.Fail("Account manager is not available yet.");
            }

            if (!TryValidateTransferRequest(accountManager, symbol, requestedAmount, destinationText, out var source, out var destination, out var amount, out var decimals, out var bigIntAmount, out var availableBalance, out var validationError))
            {
                return WalletTransactionDraftResult.Fail(validationError);
            }

            // The check for fuel happens after the estimate, once the real gas offer is known. See
            // WalletFeeRequirement.DescribeMissingFuel.
            var chain = DomainSettings.RootChainName;

            var native = !accountManager.Settings.useVmTransactions;
            if (native && !FitsNativeTransfer(bigIntAmount))
            {
                // A native transfer cannot carry this amount, see FitsNativeTransfer. It goes as the
                // VM script below, which the chain accepts for any amount.
                Log.Write($"Transfer of {symbol} goes as a VM script: amount {bigIntAmount} is above what a native transfer carries.");
                native = false;
            }

            if (native)
            {
                try
                {
                    var tokenCarbonId = Tokens.GetTokenCarbonId(symbol, accountManager.CurrentPlatform);

                    // The gas fields stay at zero until the estimate below fills them in. They take
                    // the same number of bytes whatever their value, so the transaction the
                    // estimator measures already has its final size.
                    // No expiry is set here. The send path sets it against the expiry window of the
                    // chain, at signing time, so it cannot run out while the user reads the draft.
                    var tx = new TxMsg
                    {
                        type = TxTypes.TransferFungible,
                        gasFrom = new Bytes32(source.GetPublicKey()),
                        payload = new SmallString(accountManager.WalletIdentifier),
                        msg = new TxMsgTransferFungible
                        {
                            to = new Bytes32(destination.GetPublicKey()),
                            tokenId = tokenCarbonId,
                            amount = (ulong)bigIntAmount
                        }
                    };

                    var estimate = await accountManager.CarbonFeeEstimator.EstimateCarbonAsync(tx);
                    tx.maxGas = estimate.MaxGas;
                    tx.maxData = estimate.MaxData;

                    var fuelError = _feeRequirement.DescribeMissingFuel(estimate,
                        symbol == DomainSettings.FuelTokenSymbol ? bigIntAmount : BigInteger.Zero);
                    if (fuelError != null)
                    {
                        return WalletTransactionDraftResult.Fail(fuelError);
                    }

                    var description = BuildDescription(symbol, amount, decimals, destination);
                    var plan = WalletTransactionDraft.ForCarbon(description, tx, chain, estimate);
                    return WalletTransactionDraftResult.CreateSuccess(plan, bigIntAmount);
                }
                catch (Exception e)
                {
                    return WalletTransactionDraftResult.Fail($"Something went wrong while building transaction.\n{e.Message}");
                }
            }

            try
            {
                var transferWholeKcalBalance = symbol == "KCAL" && amount == availableBalance;
                var (script, estimate) = await accountManager.ScriptFeeEstimator.BuildScriptWithGasAsync(
                    accountManager.Settings.nexusName,
                    chain,
                    null,
                    source.GetPublicKey(),
                    (gasPrice, gasLimit) =>
                    {
                        var sb = new ScriptBuilder();
                        sb.AllowGas(source, Address.Null, gasPrice, gasLimit);

                        if (transferWholeKcalBalance)
                        {
                            sb.TransferBalance(symbol, source, destination);
                        }
                        else
                        {
                            sb.TransferTokens(symbol, source, destination, bigIntAmount);
                        }

                        sb.SpendGas(source);
                        return sb.EndScript();
                    },
                    // A KCAL transfer takes the amount from the balance that also pays the gas.
                    fuelMoved: symbol == DomainSettings.FuelTokenSymbol ? bigIntAmount : BigInteger.Zero);

                // A transfer of the whole KCAL balance moves whatever is left after the gas, so only
                // the offer has to fit into the balance.
                var fuelError = _feeRequirement.DescribeMissingFuel(estimate,
                    symbol == DomainSettings.FuelTokenSymbol && !transferWholeKcalBalance ? bigIntAmount : BigInteger.Zero);
                if (fuelError != null)
                {
                    return WalletTransactionDraftResult.Fail(fuelError);
                }

                var description = BuildDescription(symbol, amount, decimals, destination);
                var plan = WalletTransactionDraft.ForSingleScript(description, script, chain, estimate, ProofOfWork.None);
                return WalletTransactionDraftResult.CreateSuccess(plan, bigIntAmount);
            }
            catch (Exception e)
            {
                return WalletTransactionDraftResult.Fail($"Something went wrong while building transaction.\n{e.Message}");
            }
        }

        private static string BuildDescription(string symbol, BigInteger amount, uint decimals, Address destination)
        {
            var precision = AccountManager.Instance?.Settings?.balanceDisplayPrecision ?? 4;
            return $"Transfer {WalletAmountFormatter.Format(amount, decimals, precision)} {symbol}\nDestination: {WalletTextFormatter.AbbreviateMiddleForDisplay(destination.Text, 6, 6)}";
        }

        private bool TryValidateTransferRequest(AccountManager accountManager, string symbol, BigInteger requestedAmount, string destinationText, out Address source, out Address destination, out BigInteger amount, out uint decimals, out BigInteger bigIntAmount, out BigInteger availableBalance, out string error)
        {
            source = Address.Null;
            destination = Address.Null;
            amount = 0;
            decimals = 0;
            bigIntAmount = 0;
            availableBalance = 0;
            error = null;

            var state = accountManager.CurrentState;
            if (state == null)
            {
                error = "Account state is unavailable.";
                return false;
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                error = $"Current platform must be {PlatformKind.Phantasma}";
                return false;
            }

            if (requestedAmount <= 0)
            {
                error = "Amount must be greater than zero.";
                return false;
            }

            try
            {
                source = Address.Parse(state.address);
            }
            catch
            {
                error = "Invalid source address.";
                return false;
            }

            try
            {
                destination = Address.Parse(destinationText);
            }
            catch
            {
                error = "Invalid destination address.";
                return false;
            }

            if (source == destination)
            {
                error = "Source and destination address must be different.";
                return false;
            }

            availableBalance = state.GetAvailableAmount(symbol);
            amount = requestedAmount;

            if (!(accountManager.Settings.devMode && accountManager.Settings.devMode_NoValidation) && amount > availableBalance)
            {
                amount = availableBalance;
            }

            if (amount <= 0 && !(accountManager.Settings.devMode && accountManager.Settings.devMode_NoValidation))
            {
                error = $"Not enough {symbol}.";
                return false;
            }

            decimals = Tokens.GetTokenDecimals(symbol, accountManager.CurrentPlatform);
            bigIntAmount = amount;

            return true;
        }

        private static BigInteger ComputeMinAmount(uint decimals, int displayPrecision)
        {
            if (decimals == 0)
            {
                return BigInteger.One;
            }

            var clampedPrecision = Math.Max(0, Math.Min(displayPrecision, (int)decimals));
            var exponent = (int)decimals - clampedPrecision;
            return BigInteger.Pow(10, exponent);
        }

    }
}
