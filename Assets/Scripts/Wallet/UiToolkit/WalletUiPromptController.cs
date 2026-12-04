using System;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;
using Poltergeist.Wallet;

namespace Poltergeist.UiToolkit
{
    /// <summary>
    /// Centralized async prompt controller for simple modal dialogs (title/caption/input + OK/Cancel).
    /// Keeps validation and key handling in one place to avoid callback soup across views.
    /// </summary>
    public sealed class WalletUiPromptController
    {
        private readonly VisualElement overlay;
        private readonly VisualElement host;
        private readonly Action<VisualElement> applyDefaultFont;
        private readonly Action onShow;
        private readonly Action onHide;
        private readonly VisualElement panel;
        private readonly Label titleLabel;
        private readonly Label captionLabel;
        private readonly Label validationLabel;
        private readonly Label warningLabel;
        private readonly TextField inputField;
        private readonly Button primaryButton;
        private readonly Button secondaryButton;

        private TaskCompletionSource<(PromptResult result, string input)> promptTcs;
        private int minLength;
        private int maxLength;
        private bool allowEmpty;
        private bool hasInput;
        private bool isPassword;
        private bool multiline;
        private bool enterConfirms = true;
        private PromptResult successResult = PromptResult.Success;
        private PromptResult cancelResult = PromptResult.Failure;
        private EventCallback<KeyUpEvent> keyHandler;

        public WalletUiPromptController(VisualElement overlay, VisualElement host, Action<VisualElement> applyDefaultFont, Action onShow = null, Action onHide = null)
        {
            this.overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.applyDefaultFont = applyDefaultFont ?? throw new ArgumentNullException(nameof(applyDefaultFont));
            this.onShow = onShow;
            this.onHide = onHide;

            panel = WalletUiModalFactory.CreateModalWindow(OnPrimaryClicked, OnSecondaryClicked, applyDefaultFont, out titleLabel, out captionLabel, out inputField, out primaryButton, out secondaryButton);
            panel.focusable = true;
            panel.tabIndex = 0;
            panel.pickingMode = PickingMode.Position;
            validationLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 13,
                    marginBottom = 6,
                    display = DisplayStyle.None,
                    whiteSpace = WhiteSpace.Normal,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            this.applyDefaultFont(validationLabel);
            warningLabel = new Label(string.Empty)
            {
                style =
                {
                    color = new Color(1f, 0.85f, 0.4f),
                    fontSize = 13,
                    marginBottom = 6,
                    display = DisplayStyle.None,
                    whiteSpace = WhiteSpace.Normal,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            this.applyDefaultFont(warningLabel);
            panel.Insert(panel.IndexOf(inputField), warningLabel);
            panel.Insert(panel.IndexOf(inputField), validationLabel);
            // Registered once, here. Doing it in ConfigureInput added one more callback to the
            // shared field for every prompt the user had ever seen.
            inputField.RegisterValueChangedCallback(evt => UpdateWarnings(evt.newValue ?? string.Empty));
            panel.style.display = DisplayStyle.None;
            host.style.flexGrow = 1;
            host.style.justifyContent = Justify.Center;
            host.style.alignItems = Align.Center;
            host.Add(panel);
        }

        public Task<(PromptResult result, string input)> ShowAsync(string title, string caption, int minLength, int maxLength, bool allowEmpty = false, bool hasInput = true, bool isPassword = true, bool multiline = false, string primaryLabel = null, string secondaryLabel = null, bool showSecondary = true, string initialValue = "", PromptResult successResult = PromptResult.Success, PromptResult cancelResult = PromptResult.Failure, bool enterConfirms = true)
        {
            // A new prompt replaces the open one. The open one ends with Failure, the answer of a
            // dismissed prompt. A button can have a result of its own, for example View on the
            // window of a transaction result. Only a press of that button may give its result.
            CancelActivePrompt();

            promptTcs = new TaskCompletionSource<(PromptResult result, string input)>(TaskCreationOptions.RunContinuationsAsynchronously);
            this.minLength = Math.Max(0, minLength);
            this.maxLength = maxLength;
            this.allowEmpty = allowEmpty || minLength <= 0;
            this.hasInput = hasInput;
            this.isPassword = isPassword;
            this.multiline = multiline;
            this.successResult = successResult;
            this.cancelResult = cancelResult;
            this.enterConfirms = enterConfirms;

            validationLabel.text = string.Empty;
            validationLabel.style.display = DisplayStyle.None;

            ConfigureButtons(primaryLabel, secondaryLabel, showSecondary);
            ConfigureInput(initialValue);

            titleLabel.text = title ?? string.Empty;
            captionLabel.text = caption ?? string.Empty;

            onShow?.Invoke();
            host.style.display = DisplayStyle.Flex;
            panel.style.display = DisplayStyle.Flex;
            overlay.style.display = DisplayStyle.Flex;
            RegisterKeyHandler();

            if (hasInput)
            {
                inputField.schedule.Execute(() => inputField.Focus()).StartingIn(50);
            }
            else
            {
                panel.schedule.Execute(() => panel.Focus()).StartingIn(20);
            }

            return promptTcs.Task;
        }

        /// <summary>
        /// Closes the open prompt as dismissed. Its caller gets Failure, whatever its buttons
        /// answer.
        /// </summary>
        public void CancelActivePrompt()
        {
            if (promptTcs == null)
            {
                HidePanel();
                return;
            }

            CompletePrompt(PromptResult.Failure, string.Empty);
        }

        private void ConfigureButtons(string primaryLabel, string secondaryLabel, bool showSecondary)
        {
            primaryButton.text = string.IsNullOrWhiteSpace(primaryLabel) ? "Confirm" : primaryLabel;
            secondaryButton.text = string.IsNullOrWhiteSpace(secondaryLabel) ? "Cancel" : secondaryLabel;
            secondaryButton.style.display = showSecondary ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void ConfigureInput(string initialValue)
        {
            inputField.isPasswordField = isPassword;
            inputField.maskChar = isPassword ? '*' : '\0';
            inputField.multiline = multiline;
            inputField.maxLength = maxLength > 0 ? maxLength : int.MaxValue;
            inputField.value = initialValue ?? string.Empty;
            inputField.visible = hasInput;
            inputField.SetEnabled(hasInput);
            WalletUiCommon.StyleModalInput(inputField, multiline, multiline ? 80 : 40);
            UpdateWarnings(initialValue ?? string.Empty);
        }

        private void OnPrimaryClicked()
        {
            if (promptTcs == null)
            {
                return;
            }

            var input = hasInput ? inputField.text ?? string.Empty : string.Empty;
            if (!allowEmpty)
            {
                if (maxLength > 0 && input.Length > maxLength)
                {
                    ShowValidation($"Input must be <= {maxLength} characters.");
                    inputField.schedule.Execute(() => inputField.Focus()).StartingIn(30);
                    return;
                }

                if (input.Length < minLength)
                {
                    ShowValidation($"Input must be >= {minLength} characters.");
                    inputField.schedule.Execute(() => inputField.Focus()).StartingIn(30);
                    return;
                }
            }

            CompletePrompt(successResult, input);
        }

        private void OnSecondaryClicked()
        {
            if (promptTcs == null)
            {
                return;
            }

            CompletePrompt(cancelResult, string.Empty);
        }

        private void CompletePrompt(PromptResult result, string input)
        {
            var tcs = promptTcs;
            promptTcs = null;
            HidePanel();
            tcs?.TrySetResult((result, input));
        }

        private void HidePanel()
        {
            UnregisterKeyHandler();
            panel.style.display = DisplayStyle.None;
            host.style.display = DisplayStyle.None;
            overlay.style.display = DisplayStyle.None;
            inputField.value = string.Empty;
            validationLabel.text = string.Empty;
            validationLabel.style.display = DisplayStyle.None;
            onHide?.Invoke();
        }

        private void ShowValidation(string message)
        {
            validationLabel.text = message ?? string.Empty;
            validationLabel.style.display = DisplayStyle.Flex;
        }

        private void RegisterKeyHandler()
        {
            UnregisterKeyHandler();
            keyHandler = evt =>
            {
                if (promptTcs == null)
                {
                    return;
                }

                if (hasInput && isPassword)
                {
                    UpdateWarnings(inputField?.text ?? string.Empty);
                }

                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    // A prompt that warns about losing money does not accept the Enter key. The
                    // user has to press the button, so a stray keystroke cannot answer for them.
                    if (enterConfirms)
                    {
                        OnPrimaryClicked();
                    }

                    evt.StopImmediatePropagation();
                }
                else if (evt.keyCode == KeyCode.Escape)
                {
                    // Escape dismisses the prompt. It does not press the second button, because
                    // that button can start an action, for example open the explorer.
                    CancelActivePrompt();
                    evt.StopImmediatePropagation();
                }
            };

            panel.RegisterCallback(keyHandler, TrickleDown.TrickleDown);
            overlay.RegisterCallback(keyHandler, TrickleDown.TrickleDown);
        }

        private void UnregisterKeyHandler()
        {
            if (keyHandler == null)
            {
                return;
            }

            panel.UnregisterCallback(keyHandler, TrickleDown.TrickleDown);
            overlay.UnregisterCallback(keyHandler, TrickleDown.TrickleDown);
            keyHandler = null;
        }

        private void UpdateWarnings(string input)
        {
            if (!hasInput || !isPassword || warningLabel == null || inputField == null)
            {
                if (warningLabel != null)
                {
                    warningLabel.style.display = DisplayStyle.None;
                }
                return;
            }

            var warnings = new System.Collections.Generic.List<string>();
            var hasNonAscii = !string.IsNullOrEmpty(input) && input.Any(ch => ch > 127);
            if (hasNonAscii)
            {
                warnings.Add("Password uses non-ASCII characters; check keyboard layout.");
            }

            if (warnings.Count == 0)
            {
                warningLabel.text = string.Empty;
                warningLabel.style.display = DisplayStyle.None;
                return;
            }

            warningLabel.text = string.Join("\n", warnings);
            warningLabel.style.display = DisplayStyle.Flex;
        }
    }
}
