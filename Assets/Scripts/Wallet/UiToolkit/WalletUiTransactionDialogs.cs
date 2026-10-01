using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.RPC.Models;
using Poltergeist.Wallet;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Unity.Core.Logging;

namespace Poltergeist.UiToolkit
{
    /// <summary>
    /// Shared UITK dialogs for transaction progress and confirmation polling.
    /// </summary>
    public sealed class WalletUiTransactionDialogs : IDisposable
    {
        private const string LogPrefix = "[UITK] ";

        private readonly WalletUiModalHost modalHost;
        private readonly Func<AccountManager> accountProvider;
        private readonly Action<string> setStatus;

        private VisualElement sendProgressPanel;
        private Label sendProgressTitle;
        private WalletUiFullHeightLabel sendProgressLabel;
        private VisualElement sendProgressFeeBlock;
        private Label sendProgressFeeLabel;
        private VisualElement confirmationPanel;
        private Label confirmationLabel;

        private VisualElement modalWindow;
        private VisualElement chainPickerPanel;
        private VisualElement copyPanel;
        private VisualElement verificationPanel;

        private CancellationTokenSource confirmationCts;
        private Hash confirmationHash = Hash.Null;
        private int confirmationCheckCount;
        private bool confirmationRefreshBalance;
        private TaskCompletionSource<PromptResult> sendProgressTcs;
        private TaskCompletionSource<(Hash hash, TransactionResult txResult, string error)> confirmationTcs;

        public WalletUiTransactionDialogs(WalletUiModalHost modalHost, Func<AccountManager> accountProvider, Action<string> setStatus)
        {
            this.modalHost = modalHost ?? throw new ArgumentNullException(nameof(modalHost));
            this.accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            this.setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));

            sendProgressPanel = BuildSendProgressPanel();
            confirmationPanel = BuildConfirmationPanel();
        }

        public void RegisterBlockingPanels(VisualElement modalWindow, VisualElement chainPickerPanel, VisualElement copyPanel, VisualElement verificationPanel)
        {
            this.modalWindow = modalWindow;
            this.chainPickerPanel = chainPickerPanel;
            this.copyPanel = copyPanel;
            this.verificationPanel = verificationPanel;
        }

        public Task<PromptResult> ShowSendProgressAsync(string description, string feeSummary, int txCount)
        {
            sendProgressTcs = new TaskCompletionSource<PromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            // The title names the number of transactions. The text below it starts with the
            // description itself, so the window does not say the same thing twice.
            if (sendProgressTitle != null)
            {
                sendProgressTitle.text = txCount > 1 ? $"Preparing {txCount} transactions" : "Preparing transaction";
            }

            if (sendProgressLabel != null)
            {
                sendProgressLabel.text = description ?? string.Empty;
            }

            if (sendProgressFeeLabel != null)
            {
                var hasFee = !string.IsNullOrWhiteSpace(feeSummary);
                sendProgressFeeLabel.text = hasFee ? feeSummary : string.Empty;
                sendProgressFeeBlock.style.display = hasFee ? DisplayStyle.Flex : DisplayStyle.None;
            }

            HideOtherPanels();
            sendProgressPanel.style.display = DisplayStyle.Flex;
            modalHost.ShowPanel(sendProgressPanel);

            return sendProgressTcs.Task;
        }

        public Task<(Hash hash, TransactionResult txResult, string error)> StartConfirmationAsync(Hash hash, bool refreshBalanceAfterConfirmation)
        {
            confirmationHash = hash;
            confirmationRefreshBalance = refreshBalanceAfterConfirmation;
            confirmationTcs = new TaskCompletionSource<(Hash hash, TransactionResult txResult, string error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            confirmationCheckCount = 0;

            confirmationCts?.Cancel();
            confirmationCts = new CancellationTokenSource();

            ShowConfirmationPanel(hash);
            PollConfirmationAsync(confirmationCts.Token).Forget(ex => Log.WriteWarning($"{LogPrefix}Confirmation polling failed: {ex}"));
            return confirmationTcs.Task;
        }

        public void HideTransactionPanels()
        {
            sendProgressPanel.style.display = DisplayStyle.None;
            confirmationPanel.style.display = DisplayStyle.None;
            modalHost.HidePanel();
            sendProgressTcs?.TrySetResult(PromptResult.Failure);
            sendProgressTcs = null;
            confirmationTcs?.TrySetResult((Hash.Null, null, "Confirmation cancelled"));
            confirmationTcs = null;
            confirmationCts?.Cancel();
            confirmationCts = null;
            confirmationHash = Hash.Null;
            confirmationCheckCount = 0;
        }

        public void Dispose()
        {
            confirmationCts?.Cancel();
            confirmationCts = null;
        }

        private VisualElement BuildSendProgressPanel()
        {
            var panel = WalletUiCommon.CreateModalPanel(540, 900);
            // These two dialogs hang on the centered modal overlay, so a percentage width with a
            // hard cap stays full-size on desktop (capped at 540) but shrinks to fit a phone screen.
            panel.style.width = new Length(100, LengthUnit.Percent);
            panel.style.maxWidth = 540;
            // The height is capped the same way the list dialog caps it. The description can be
            // long, and without a cap the panel grew past the screen and its text was drawn over
            // the title and over the buttons.
            panel.style.maxHeight = new Length(90, LengthUnit.Percent);
            panel.style.minHeight = 0;
            panel.style.flexShrink = 1;
            panel.style.flexGrow = 0;
            panel.style.overflow = Overflow.Hidden;
            panel.style.display = DisplayStyle.None;

            sendProgressTitle = new Label("Preparing transaction")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    flexShrink = 0
                }
            };
            ApplyDefaultFont(sendProgressTitle);
            panel.Add(sendProgressTitle);

            sendProgressLabel = new WalletUiFullHeightLabel(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    whiteSpace = WhiteSpace.Normal,
                    marginBottom = 12
                }
            };
            ApplyDefaultFont(sendProgressLabel);

            // The text sits in a scroll view, so the title and the buttons keep their place
            // whatever the description says.
            panel.Add(WalletUiCommon.CreateTextScrollView(sendProgressLabel));

            // The price sits under the text, in a block that does not scroll. A long description
            // then cannot push the price out of sight while the Send button stays visible. The
            // line on top sets the price apart from the text.
            sendProgressFeeBlock = new VisualElement
            {
                style =
                {
                    flexShrink = 0,
                    borderTopWidth = 1,
                    borderTopColor = WalletUiTheme.Divider,
                    paddingTop = 10,
                    display = DisplayStyle.None
                }
            };
            sendProgressFeeLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    whiteSpace = WhiteSpace.Normal
                }
            };
            ApplyDefaultFont(sendProgressFeeLabel);
            sendProgressFeeBlock.Add(sendProgressFeeLabel);
            panel.Add(sendProgressFeeBlock);

            var buttons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.FlexEnd,
                    marginTop = 8,
                    flexShrink = 0
                }
            };
            var cancelBtn = WalletUiCommon.CreateSecondaryButton("Cancel", OnSendProgressCancel, 16, 36);
            cancelBtn.style.minWidth = 110;
            var confirmBtn = WalletUiCommon.CreateOutlineButton("Send", OnSendProgressConfirm, 16, 36);
            confirmBtn.style.minWidth = 110;
            confirmBtn.style.marginLeft = 10;
            buttons.Add(cancelBtn);
            buttons.Add(confirmBtn);
            panel.Add(buttons);

            WalletUiCommon.RegisterModalKeyHandlers(panel, OnSendProgressConfirm, OnSendProgressCancel, focusPanel: true);

            return panel;
        }

        private VisualElement BuildConfirmationPanel()
        {
            var panel = WalletUiCommon.CreateModalPanel(540, 900);
            // These two dialogs hang on the centered modal overlay, so a percentage width with a
            // hard cap stays full-size on desktop (capped at 540) but shrinks to fit a phone screen.
            panel.style.width = new Length(100, LengthUnit.Percent);
            panel.style.maxWidth = 540;
            panel.style.display = DisplayStyle.None;

            var title = new Label("Confirming transaction")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleCenter
                }
            };
            ApplyDefaultFont(title);
            panel.Add(title);

            confirmationLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    whiteSpace = WhiteSpace.Normal,
                    marginBottom = 12
                }
            };
            ApplyDefaultFont(confirmationLabel);
            panel.Add(confirmationLabel);

            return panel;
        }

        private void OnSendProgressCancel()
        {
            CompleteSendProgress(PromptResult.Failure);
        }

        private void OnSendProgressConfirm()
        {
            CompleteSendProgress(PromptResult.Success);
        }

        private void CompleteSendProgress(PromptResult result)
        {
            sendProgressPanel.style.display = DisplayStyle.None;
            modalHost.HidePanel();

            var tcs = sendProgressTcs;
            sendProgressTcs = null;
            tcs?.TrySetResult(result);
        }

        private void ShowConfirmationPanel(Hash hash)
        {
            if (confirmationLabel != null)
            {
                // The title already says "Confirming transaction", so the text names the hash alone.
                confirmationLabel.text = $"Hash: {WalletTextFormatter.AbbreviateMiddleForDisplay(hash.ToString())}";
            }

            HideOtherPanels();
            confirmationPanel.style.display = DisplayStyle.Flex;
            modalHost.ShowPanel(confirmationPanel);
        }

        private async Task PollConfirmationAsync(CancellationToken token)
        {
            const int confirmationDelayMs = 3000;

            while (!token.IsCancellationRequested)
            {
                var accountManager = accountProvider();
                if (accountManager == null)
                {
                    CompleteConfirmation(Hash.Null, null, "Account is not ready.");
                    return;
                }

                var checkIndex = ++confirmationCheckCount;
                var tcs = new TaskCompletionSource<(TransactionResult txResult, string error)>();
                accountManager.RequestConfirmation(confirmationHash.ToString(), checkIndex, (txResult, error) =>
                {
                    tcs.TrySetResult((txResult, error));
                });

                (TransactionResult txResult, string error) = await tcs.Task;

                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (string.IsNullOrEmpty(error))
                {
                    CompleteConfirmation(confirmationHash, txResult, null);
                    return;
                }

                if (string.Equals(error, "pending", StringComparison.OrdinalIgnoreCase))
                {
                    UpdateConfirmationLabel(checkIndex);
                }
                else
                {
                    CompleteConfirmation(confirmationHash, txResult, error);
                    return;
                }

                try
                {
                    await Task.Delay(confirmationDelayMs, token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
            }
        }

        private void UpdateConfirmationLabel(int checkIndex)
        {
            if (confirmationLabel != null)
            {
                confirmationLabel.text = $"Hash: {WalletTextFormatter.AbbreviateMiddleForDisplay(confirmationHash.ToString())} ({checkIndex})";
            }
        }

        private void CompleteConfirmation(Hash hash, TransactionResult txResult, string error)
        {
            var tcs = confirmationTcs;
            confirmationTcs = null;
            confirmationCts?.Cancel();
            confirmationCts = null;
            confirmationCheckCount = 0;

            confirmationPanel.style.display = DisplayStyle.None;
            modalHost.HidePanel();

            if (string.IsNullOrEmpty(error))
            {
                setStatus($"Transaction sent: {hash}");
            }
            else
            {
                setStatus(error);
            }

            if (string.IsNullOrEmpty(error) && confirmationRefreshBalance)
            {
                var accountManager = accountProvider();
                accountManager?.RefreshBalances(true, () =>
                {
                    accountManager.RefreshHistory(true);
                    tcs?.TrySetResult((hash, txResult, error));
                });
                return;
            }

            if (string.IsNullOrEmpty(error))
            {
                accountProvider()?.RefreshHistory(true);
            }

            tcs?.TrySetResult((hash, txResult, error));
        }

        private void HideOtherPanels()
        {
            if (modalWindow != null)
            {
                modalWindow.style.display = DisplayStyle.None;
            }

            if (chainPickerPanel != null)
            {
                chainPickerPanel.style.display = DisplayStyle.None;
            }

            if (copyPanel != null)
            {
                copyPanel.style.display = DisplayStyle.None;
            }

            if (verificationPanel != null)
            {
                verificationPanel.style.display = DisplayStyle.None;
            }
        }

        private static void ApplyDefaultFont(VisualElement element)
        {
            WalletUiCommon.ApplyDefaultFont(element);
        }
    }
}
