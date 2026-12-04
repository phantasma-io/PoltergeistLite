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

        /// <summary>
        /// Shows the last confirmation before the transaction is sent. The price is shown apart
        /// from the description, so a long description cannot push it out of sight.
        /// <paramref name="feeSummary"/> is null when the platform has no price to show.
        /// </summary>
        Task<PromptResult> ShowSendProgressAsync(string description, string feeSummary, int txCount);

        /// <summary>
        /// Asks the user whether to send a transaction the chain is expected to reject. Returns
        /// true when the user chooses to send it. The safe answer is the default one.
        /// </summary>
        Task<bool> ConfirmSendAnywayAsync(string warning);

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
            var (feeSummary, sendWarning) = DescribePrice(accountManager, draft);
            // The password prompt shows everything in one text: the description, then the price,
            // then the warning.
            var description = JoinDescription(draft.Description, feeSummary, sendWarning);

            if (!await ConfirmSendRiskAsync(accountManager, draft))
            {
                return (Hash.Null, null, null); // cancelled
            }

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
            // The confirmation shows the price in a block of its own under the text, so a long
            // description cannot push it out of sight. The warning stays with the text.
            var confirmationText = JoinDescription(draft.Description, null, sendWarning);
            var prepResult = await _ui.ShowSendProgressAsync(confirmationText, feeSummary, txCount);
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

                if (draft.PrebuiltTransaction != null)
                {
                    return await SendPrebuiltAsync(accountManager, draft, refreshBalanceAfterConfirmation);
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

        /// <summary>
        /// Asks the user before sending a transaction the node could not clear. Returns true when
        /// there is nothing to ask about, or when the user chose to send it anyway.
        /// </summary>
        /// <remarks>
        /// A verdict comes from the node running the transaction against the chain as it is now.
        /// It is a warning and not a refusal. The chain moves on between the dry run and the block,
        /// so a verdict can be wrong, and a wrong one used to leave the user unable to send at all.
        /// Going on has a price: the chain bills the work it did before it stopped, and at most
        /// the whole offer. The user is told that price and decides.
        /// </remarks>
        private async Task<bool> ConfirmSendRiskAsync(AccountManager accountManager, WalletTransactionDraft draft)
        {
            if (!NeedsSendAnywayConfirmation(draft, accountManager.CurrentPlatform))
            {
                return true;
            }

            var feeDecimals = Tokens.GetTokenDecimals(DomainSettings.FuelTokenSymbol, accountManager.CurrentPlatform);
            return await _ui.ConfirmSendAnywayAsync(DescribeSendWarning(draft.Fee, feeDecimals));
        }

        /// <summary>
        /// Returns true when the user has to answer for this draft before it is sent, because the
        /// node's dry run said it would fail, or because the node could not price it.
        /// </summary>
        /// <remarks>
        /// A transaction a dapp built is asked about like any other. The prompt that allowed the
        /// dapp runs before the transaction is priced, so the user agreed to nothing about the
        /// verdict there. The send panel accepts the Enter key, so without this question a stray
        /// keystroke would pay the whole offer of a transaction the chain is expected to reject.
        /// </remarks>
        public static bool NeedsSendAnywayConfirmation(WalletTransactionDraft draft, PlatformKind platform)
        {
            return platform == PlatformKind.Phantasma
                && draft?.Fee != null
                && draft.Fee.Warning != WalletFeeEstimate.WarningKind.None;
        }

        /// <summary>
        /// Returns the warning shown before a transaction the node could not clear is sent, or
        /// null when there is nothing to warn about. The node's dry run rejected the transaction,
        /// and the text names the reason; or the node refused to dry-run the script, because it is
        /// above the node's work budget; or no dry run confirmed the fee of a script of several
        /// operations. Each one says what sending it anyway can cost.
        /// </summary>
        /// <remarks>
        /// The number shown is the offer, <see cref="WalletFeeEstimate.MaxGas"/>, and not the
        /// expected bill. The expected bill says what a transaction that works costs, and this one
        /// may not work.
        /// A transaction the chain stops part way is billed for the work it did before it stopped,
        /// which is less than the offer. A transaction whose offer is too small to finish is billed
        /// the whole offer. The text therefore names the offer as the most it can cost, and does
        /// not promise the whole of it will be taken.
        /// The storage deposit is a different matter. It is only taken for rows that are really
        /// written, so a transaction that stops gives it back.
        /// </remarks>
        public static string DescribeSendWarning(WalletFeeEstimate fee, uint fuelDecimals)
        {
            if (fee == null || fee.Warning == WalletFeeEstimate.WarningKind.None)
            {
                return null;
            }

            var offer = $"{WalletAmountFormatter.Format(fee.MaxGasAmount, fuelDecimals)} {DomainSettings.FuelTokenSymbol}";
            if (fee.Warning == WalletFeeEstimate.WarningKind.CannotEstimate)
            {
                return $"The network cannot estimate this transaction. It may fail and lose up to {offer}.";
            }

            if (fee.Warning == WalletFeeEstimate.WarningKind.FeeNotConfirmed)
            {
                return $"The network did not confirm the fee. The transaction may fail and lose up to {offer}.";
            }

            var warning = "This transaction is expected to fail on-chain.\n" +
                          $"Reason: {fee.AbortReason}\n" +
                          $"If you send it, it does nothing and you still pay for the work the chain does, up to the whole offer of {offer}.";

            if (fee.MaxData > 0)
            {
                warning += " The storage deposit is returned.";
            }

            return warning;
        }

        /// <summary>
        /// Returns the line the confirmation shows for the storage deposit. It names the SOUL the
        /// transaction leaves with the chain, or the SOUL it brings back. Returns null when that
        /// amount prints as zero.
        /// </summary>
        /// <remarks>
        /// The chain settles the deposit of a transaction as one amount. It takes the current price
        /// for every row the transaction creates. It gives back what a row paid when the transaction
        /// deletes that row. The SOUL balance of the payer moves by the difference, so the line
        /// shows the difference.
        /// A transfer of an NFT deletes the row of the sender and creates one for the recipient. A
        /// row written before gas model v2 gives back its old price, which is tiny next to the
        /// current one. A row written after it gives back the current price, and then the two
        /// cancel out.
        /// The refund goes to whoever deletes a row. After a transfer, the new rows belong to the
        /// recipient. So the line does not promise the payer his deposit back.
        /// </remarks>
        public static string DescribeStorageDeposit(WalletFeeEstimate fee, uint soulDecimals)
        {
            if (fee == null)
            {
                return null;
            }

            var net = (BigInteger)fee.ExpectedEscrowAtoms - fee.ExpectedRefundAtoms;
            var amount = WalletAmountFormatter.Format(BigInteger.Abs(net), soulDecimals);
            // A net below the shown precision prints as 0. A line that says 0 tells the user
            // nothing.
            if (amount == "0")
            {
                return null;
            }

            if (net > 0)
            {
                // Without the node's dry run the escrow is an upper bound.
                var qualifier = fee.IsExact ? string.Empty : "up to ";
                return $"Storage deposit: {qualifier}{amount} {DomainSettings.StakingTokenSymbol}";
            }

            return $"Storage deposit returned: {amount} {DomainSettings.StakingTokenSymbol}";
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

        /// <summary>
        /// Returns the price lines of a transaction: the fee, and the storage deposit when there
        /// is one. Returns the line that says the fee is unknown when the transaction has no price.
        /// </summary>
        /// <remarks>
        /// The fee is the bill the chain is expected to settle. It is not the ceiling the
        /// transaction offers. The unused part of an offer is returned, so the ceiling would
        /// overstate the cost.
        /// The two parts of the cost are shown separately, because they behave differently. The
        /// KCAL fee is spent. The SOUL storage deposit stays with the rows the transaction writes,
        /// see <see cref="DescribeStorageDeposit"/>.
        /// </remarks>
        public static string DescribeFeeSummary(WalletFeeEstimate fee, uint feeDecimals, uint soulDecimals)
        {
            // Some dapp transactions have no honest number at all. Their script could not be read,
            // and the dry-run is not available. Say so instead of inventing one.
            if (fee == null)
            {
                return "Fee: unknown (this transaction could not be priced).";
            }

            // Without the node's dry-run these numbers are Tier-1 bounds. They assume the largest
            // number of new rows and a budget for the work of a script. "up to" is therefore the
            // honest way to show them.
            var qualifier = fee.IsExact ? string.Empty : "up to ";
            var summary = $"Fee: {qualifier}{WalletAmountFormatter.Format(fee.ExpectedGasBillAmount, feeDecimals)} {DomainSettings.FuelTokenSymbol}";

            var depositLine = DescribeStorageDeposit(fee, soulDecimals);
            if (depositLine != null)
            {
                summary += "\n" + depositLine;
            }

            return summary;
        }

        // Returns the price lines and the send warning of a draft. Both are null on a platform
        // other than Phantasma, which has no price to show.
        private static (string feeSummary, string sendWarning) DescribePrice(AccountManager accountManager, WalletTransactionDraft draft)
        {
            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return (null, null);
            }

            // The estimate was computed against the live gas config while the draft was built.
            var feeDecimals = Tokens.GetTokenDecimals(DomainSettings.FuelTokenSymbol, accountManager.CurrentPlatform);
            var soulDecimals = Tokens.GetTokenDecimals(DomainSettings.StakingTokenSymbol, accountManager.CurrentPlatform);
            // The dry-run verdict travels with the fee, so every screen that shows a confirmation
            // shows it, including the one a dapp transaction goes through.
            return (DescribeFeeSummary(draft.Fee, feeDecimals, soulDecimals), DescribeSendWarning(draft.Fee, feeDecimals));
        }

        // Joins the description with what the wallet adds to it: the price on the next line, and
        // the warning after an empty line.
        private static string JoinDescription(string description, string feeSummary, string sendWarning)
        {
            var text = description;
            if (feeSummary != null)
            {
                text += "\n" + feeSummary;
            }

            if (sendWarning != null)
            {
                text += "\n\n" + sendWarning;
            }

            return text;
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

        // A transaction a dApp built goes out as it is: the account's signature is added to the
        // dApp's bytes and nothing else changes (Link v5, spec §9.5). The dialogs before this point
        // are the same as for a transaction the wallet built.
        private async Task<(Hash hash, TransactionResult txResult, string error)> SendPrebuiltAsync(AccountManager accountManager, WalletTransactionDraft draft, bool refreshBalanceAfterConfirmation)
        {
            var tcs = new TaskCompletionSource<(Hash hash, string error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            accountManager.SendPrebuiltTransaction(draft.PrebuiltTransaction, draft.PrebuiltSignatureKind, (hash, error) => tcs.TrySetResult((hash, error)));
            var sendResult = await tcs.Task;
            if (string.IsNullOrEmpty(sendResult.error))
            {
                return await _ui.ShowConfirmationAsync(sendResult.hash, refreshBalanceAfterConfirmation);
            }

            await _ui.ShowErrorAsync(sendResult.error);
            return (Hash.Null, null, sendResult.error);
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
