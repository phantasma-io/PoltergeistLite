using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.VM;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.Unity.Core.Logging;
using Poltergeist;

namespace Poltergeist.Wallet
{
    public interface IWalletTransactionUi
    {
        Task<PromptResult> RequestPasswordAsync(string description, PlatformKind platform);
        Task<PromptResult> ShowSendProgressAsync(string description, int txCount);
        void PushSendingState();
        void PopSendingState();
        Task<(Hash hash, TransactionResult txResult, string error)> ShowConfirmationAsync(Hash hash, bool refreshBalanceAfterConfirmation);
        Task ShowErrorAsync(string message);
    }

    /// <summary>
    /// Drives a draft through the steps that send it: the password prompt, the progress display,
    /// the submission and the confirmation.
    /// </summary>
    public sealed class WalletTransactionOrchestrator
    {
        private readonly Func<AccountManager> _accountProvider;
        private readonly IWalletTransactionUi _ui;

        public WalletTransactionOrchestrator(Func<AccountManager> accountProvider, IWalletTransactionUi ui)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        }

        // A wrapper for callers that still report completion through a callback.
        public void SendTransactionDraft(WalletTransactionDraft draft, bool refreshBalanceAfterConfirmation, Action<Hash, TransactionResult, string> callback)
        {
            async void ExecuteAsync()
            {
                try
                {
                    var result = await SendTransactionDraftAsync(draft, refreshBalanceAfterConfirmation);
                    callback?.Invoke(result.hash, result.txResult, result.error);
                }
                catch (Exception ex)
                {
                    // Nothing above this line awaits inside a guard. An exception thrown here would
                    // therefore escape an async void method and bring the process down. It is
                    // reported through the callback instead.
                    Log.WriteWarning($"Transaction send failed: {ex}");
                    callback?.Invoke(Hash.Null, null, ex.Message);
                }
            }

            ExecuteAsync();
        }

        public async Task<(Hash hash, TransactionResult txResult, string error)> SendTransactionDraftAsync(WalletTransactionDraft draft, bool refreshBalanceAfterConfirmation)
        {
            if (draft == null)
            {
                await _ui.ShowErrorAsync("Invalid transaction draft.");
                return (Hash.Null, null, "Invalid transaction draft.");
            }

            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                await _ui.ShowErrorAsync("Account manager is not available yet.");
                return (Hash.Null, null, "Account manager is not available yet.");
            }

            var scripts = BuildScriptList(draft);
            var description = AppendEstimatedFeeIfNeeded(accountManager, draft);

            var auth = await _ui.RequestPasswordAsync(description, accountManager.CurrentPlatform);
            if (auth != PromptResult.Success)
            {
                if (auth == PromptResult.Failure)
                {
                    await _ui.ShowErrorAsync("Authorization failed.");
                    return (Hash.Null, null, "Authorization failed.");
                }

                return (Hash.Null, null, null); // cancelled
            }

            var txCount = draft.IsCarbonTransaction ? 1 : scripts.Count;
            var prepResult = await _ui.ShowSendProgressAsync(BuildPreparingCaption(description, txCount), txCount);
            if (prepResult != PromptResult.Success)
            {
                return (Hash.Null, null, null); // cancelled
            }

            _ui.PushSendingState();
            try
            {
                if (draft.IsCarbonTransaction && draft.CarbonTx.HasValue)
                {
                    return await SendCarbonAsync(accountManager, draft, refreshBalanceAfterConfirmation);
                }

                if (scripts.Count > 1)
                {
                    return await SendMultipleScriptsAsync(accountManager, draft, scripts, refreshBalanceAfterConfirmation);
                }

                if (scripts.Count == 1)
                {
                    return await SendSingleScriptAsync(accountManager, draft, scripts[0], refreshBalanceAfterConfirmation);
                }

                await _ui.ShowErrorAsync("Transaction draft does not contain any scripts.");
                return (Hash.Null, null, "Transaction draft does not contain any scripts.");
            }
            finally
            {
                _ui.PopSendingState();
            }
        }

        private static string BuildPreparingCaption(string description, int txCount)
        {
            return txCount > 1
                ? $"Preparing {txCount} transactions...\n{description}"
                : $"Preparing transaction...\n{description}";
        }

        private List<byte[]> BuildScriptList(WalletTransactionDraft draft)
        {
            if (draft.Script != null)
            {
                return new List<byte[]> { draft.Script };
            }

            if (draft.Scripts != null && draft.Scripts.Count > 0)
            {
                return draft.Scripts.ToList();
            }

            return new List<byte[]>();
        }

        // Shows the bill the chain is expected to settle. It does not show the ceiling the
        // transaction offers. The unused part of an offer is returned, so the ceiling would
        // overstate the cost.
        // The estimate was computed against the live gas config while the draft was built.
        // The two parts of the cost are shown separately, because they behave differently. The KCAL
        // fee is spent. The SOUL storage deposit comes back when the rows it paid for are deleted.
        private string AppendEstimatedFeeIfNeeded(AccountManager accountManager, WalletTransactionDraft draft)
        {
            var description = draft.Description;

            if (accountManager.CurrentPlatform == PlatformKind.Phantasma)
            {
                var fee = draft.Fee;
                // Some dapp transactions have no honest number at all. Their script could not be
                // read, and the dry-run is not available. Say so instead of inventing one.
                if (fee == null)
                {
                    return description + "\nFee: unknown (this transaction could not be priced).";
                }

                // Without the node's dry-run these numbers are Tier-1 bounds. They assume the
                // largest number of new rows and a budget for the work of a script. "up to" is
                // therefore the honest way to show them.
                var qualifier = fee.IsExact ? string.Empty : "up to ";
                var feeDecimals = Tokens.GetTokenDecimals(DomainSettings.FuelTokenSymbol, accountManager.CurrentPlatform);
                description += $"\nFee: {qualifier}{WalletAmountFormatter.Format(fee.ExpectedGasBillAmount, feeDecimals)} {DomainSettings.FuelTokenSymbol}";

                if (fee.ExpectedEscrowAtoms > 0)
                {
                    var soulDecimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);
                    description += $"\nStorage deposit (refundable): {qualifier}{WalletAmountFormatter.Format(fee.ExpectedEscrowAtoms, soulDecimals)} {DomainSettings.StakingTokenSymbol}";
                }

                if (fee.ExpectedRefundAtoms > 0)
                {
                    var soulDecimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);
                    description += $"\nStorage deposit returned: {WalletAmountFormatter.Format(fee.ExpectedRefundAtoms, soulDecimals)} {DomainSettings.StakingTokenSymbol}";
                }
            }

            return description;
        }

        private async Task<(Hash hash, TransactionResult txResult, string error)> SendCarbonAsync(AccountManager accountManager, WalletTransactionDraft draft, bool refreshBalanceAfterConfirmation)
        {
            var sendResult = await SignAndSendCarbonAsync(accountManager, draft.CarbonTx.Value);
            if (string.IsNullOrEmpty(sendResult.error))
            {
                return await _ui.ShowConfirmationAsync(sendResult.hash, refreshBalanceAfterConfirmation);
            }

            await _ui.ShowErrorAsync("Cannot send transaction. Details:\n" + sendResult.error);
            return (sendResult.hash == Hash.Null ? Hash.Null : sendResult.hash, null, sendResult.error);
        }

        private async Task<(Hash hash, TransactionResult txResult, string error)> SendSingleScriptAsync(AccountManager accountManager, WalletTransactionDraft draft, byte[] script, bool refreshBalanceAfterConfirmation)
        {
            var sendResult = await SignAndSendTransactionAsync(accountManager, draft.Chain, script, draft.Payload);
            if (string.IsNullOrEmpty(sendResult.error))
            {
                return await _ui.ShowConfirmationAsync(sendResult.hash, refreshBalanceAfterConfirmation);
            }

            var errorText = string.IsNullOrEmpty(sendResult.error) ? "Unknown error." : sendResult.error;
            await _ui.ShowErrorAsync(errorText);
            return (Hash.Null, null, errorText);
        }

        private async Task<(Hash hash, TransactionResult txResult, string error)> SendMultipleScriptsAsync(AccountManager accountManager, WalletTransactionDraft draft, IReadOnlyList<byte[]> scripts, bool refreshBalanceAfterConfirmation)
        {
            if (scripts.Count == 0)
            {
                await _ui.ShowErrorAsync("Transaction draft does not contain any scripts.");
                return (Hash.Null, null, "Transaction draft does not contain any scripts.");
            }

            var sendResult = await SignAndSendTransactionAsync(accountManager, draft.Chain, scripts[0], draft.Payload);
            if (string.IsNullOrEmpty(sendResult.error) && sendResult.hash != Hash.Null)
            {
                var isLast = scripts.Count == 1;
                var confirmation = await _ui.ShowConfirmationAsync(sendResult.hash, isLast && refreshBalanceAfterConfirmation);
                if (!string.IsNullOrEmpty(confirmation.error) || isLast)
                {
                    return confirmation;
                }

                return await SendMultipleScriptsAsync(accountManager, draft, scripts.Skip(1).ToList(), refreshBalanceAfterConfirmation);
            }

            var errorText = string.IsNullOrEmpty(sendResult.error) ? "Error sending transaction." : sendResult.error;
            await _ui.ShowErrorAsync(errorText);
            return (Hash.Null, null, errorText);
        }

        private static Task<(Hash hash, string error)> SignAndSendTransactionAsync(AccountManager accountManager, string chain, byte[] script, byte[] payload)
        {
            var tcs = new TaskCompletionSource<(Hash hash, string error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            accountManager.SignAndSendTransaction(chain, script, payload, (hash, error) => tcs.TrySetResult((hash, error)));
            return tcs.Task;
        }

        private static Task<(Hash hash, string error)> SignAndSendCarbonAsync(AccountManager accountManager, TxMsg tx)
        {
            var tcs = new TaskCompletionSource<(Hash hash, string error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            accountManager.SignAndSendCarbonTransaction(tx, (hash, error) => tcs.TrySetResult((hash, error)));
            return tcs.Task;
        }
    }
}
