using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace Poltergeist.UiToolkit
{
    /// <summary>
    /// Reusable UI Toolkit factory for common wallet modals (input, chain picker, copy, verification).
    /// </summary>
    public static class WalletUiModalFactory
    {
        public static VisualElement CreateOverlay()
        {
            return WalletUiCommon.CreateModalOverlay();
        }

        public static VisualElement CreateModalWindow(Action onPrimary, Action onSecondary, Action<VisualElement> applyDefaultFont, out Label title, out Label caption, out TextField input, out Button primary, out Button secondary)
        {
            var window = WalletUiCommon.CreateModalPanel(540, 900);
            window.style.maxWidth = new Length(95, LengthUnit.Percent);
            // The caption of this window carries the whole transaction description, including the
            // fee and any warning, and those lines sit at its end. Without a cap the window grew
            // past the screen and pushed them out of sight, so the user answered without seeing
            // them.
            window.style.maxHeight = new Length(90, LengthUnit.Percent);
            window.style.minHeight = 0;
            window.style.flexShrink = 1;
            window.style.flexGrow = 0;
            window.style.overflow = Overflow.Hidden;

            title = new Label("Input")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    unityTextAlign = TextAnchor.MiddleLeft,
                    marginBottom = 8,
                    flexShrink = 0
                }
            };
            applyDefaultFont?.Invoke(title);
            window.Add(title);

            caption = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleLeft,
                    whiteSpace = WhiteSpace.Normal,
                    marginBottom = 10
                }
            };
            applyDefaultFont?.Invoke(caption);

            // The caption scrolls. Everything below it, which is the input and the buttons, keeps
            // its place. See the note on the body of the send panel for why the flex values of the
            // helper are changed here.
            var captionScroll = WalletUiCommon.CreateScrollView();
            captionScroll.style.flexGrow = 0;
            captionScroll.style.flexBasis = StyleKeyword.Auto;
            captionScroll.style.flexShrink = 1;
            captionScroll.Add(caption);
            window.Add(captionScroll);

            input = new TextField
            {
                multiline = false,
                isPasswordField = false,
                maskChar = '*',
            };
            WalletUiCommon.StyleModalInput(input, false, 40);
            input.style.flexShrink = 0;
            window.Add(input);

            var modalButtons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.FlexEnd,
                    marginTop = 4,
                    flexShrink = 0
                }
            };
            applyDefaultFont?.Invoke(modalButtons);

            secondary = WalletUiCommon.CreateSecondaryButton("Cancel", onSecondary, 16, 36);
            secondary.style.minWidth = 110;
            primary = WalletUiCommon.CreateOutlineButton("Confirm", onPrimary, 16, 36);
            primary.style.minWidth = 110;
            primary.style.marginLeft = 10;
            modalButtons.Add(secondary);
            modalButtons.Add(primary);
            window.Add(modalButtons);

            return window;
        }

        public static VisualElement CreateChainPickerPanel(Action<string> onSelect, Action onCancel, Action<VisualElement> applyDefaultFont)
        {
            var panel = WalletUiCommon.CreateModalPanel(520, 820);
            panel.style.display = DisplayStyle.None;

            var title = new Label("Select chain")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            applyDefaultFont?.Invoke(title);
            panel.Add(title);

            var caption = new Label("Choose which chain to use")
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 15,
                    marginBottom = 12,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            applyDefaultFont?.Invoke(caption);
            panel.Add(caption);

            var buttons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.Center,
                    alignItems = Align.Center
                }
            };

            void AddChainButton(string text)
            {
                var btn = WalletUiCommon.CreateOutlineButton(text, () => onSelect?.Invoke(text), 18, 42);
                btn.style.minWidth = 140;
                if (buttons.childCount > 0)
                {
                    btn.style.marginLeft = 10;
                }
                buttons.Add(btn);
            }

            AddChainButton("Phantasma");
            AddChainButton("Ethereum");
            AddChainButton("Neo Legacy");

            panel.Add(buttons);

            var actions = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.FlexEnd,
                    marginTop = 16
                }
            };
            var cancelButton = WalletUiCommon.CreateSecondaryButton("Cancel", onCancel, 16, 36);
            cancelButton.style.minWidth = 110;
            actions.Add(cancelButton);
            panel.Add(actions);

            return panel;
        }

        public static VisualElement CreateCopyPanel(Action onCopy, Action onClose, Action<VisualElement> applyDefaultFont, out Label title, out Label caption, out TextField valueField)
        {
            var panel = WalletUiCommon.CreateModalPanel(540, 900);
            panel.style.maxWidth = new Length(95, LengthUnit.Percent);
            panel.style.display = DisplayStyle.None;

            title = new Label("Copy value")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            applyDefaultFont?.Invoke(title);
            panel.Add(title);

            caption = new Label("Copy the value below")
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 15,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            applyDefaultFont?.Invoke(caption);
            panel.Add(caption);

            valueField = new TextField
            {
                multiline = true,
                isPasswordField = false,
                isReadOnly = true
            };
            WalletUiCommon.StyleModalInput(valueField, true, 80);
            panel.Add(valueField);

            var buttons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.FlexEnd,
                    alignItems = Align.Center,
                    marginTop = 4
                }
            };

            var closeBtn = WalletUiCommon.CreateSecondaryButton("Close", onClose, 16, 36);
            closeBtn.style.minWidth = 110;
            buttons.Add(closeBtn);

            var copyBtn = WalletUiCommon.CreateOutlineButton("Copy", onCopy, 16, 36);
            copyBtn.style.minWidth = 110;
            copyBtn.style.marginLeft = 10;
            buttons.Add(copyBtn);

            panel.Add(buttons);

            return panel;
        }

        public static VisualElement CreateVerificationPanel(Action onOk, Action<VisualElement> applyDefaultFont, out Label messageLabel)
        {
            var panel = WalletUiCommon.CreateModalPanel(520, 820);
            panel.style.display = DisplayStyle.None;

            var title = new Label("Verification result")
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            applyDefaultFont?.Invoke(title);
            panel.Add(title);

            messageLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleLeft,
                    marginBottom = 12,
                    whiteSpace = WhiteSpace.Normal
                }
            };
            applyDefaultFont?.Invoke(messageLabel);
            panel.Add(messageLabel);

            var buttons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.Center
                }
            };
            var okBtn = WalletUiCommon.CreateOutlineButton("OK", onOk, 16, 36);
            okBtn.style.minWidth = 110;
            buttons.Add(okBtn);
            panel.Add(buttons);

            return panel;
        }

        public static VisualElement CreateQrScannerPanel(string titleText, string hintText, Action onCancel, Action<VisualElement> applyDefaultFont, bool withPasteButton, out Image preview, out Label status, out Button pasteButton)
        {
            var panel = WalletUiCommon.CreateModalPanel(460, 460);
            // Fit narrow (mobile) screens: responsive width capped on desktop so the dialog does
            // not run past the screen edge.
            panel.style.width = new Length(100, LengthUnit.Percent);
            panel.style.maxWidth = 460;
            panel.style.display = DisplayStyle.None;

            var title = new Label(string.IsNullOrWhiteSpace(titleText) ? "Scan QR" : titleText)
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 20,
                    color = WalletUiTheme.TextPrimary,
                    marginBottom = 10,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            applyDefaultFont?.Invoke(title);
            panel.Add(title);

            // The live preview is rotated to correct the camera orientation. A fixed-size box with
            // clipped overflow keeps the rotated feed within its bounds so it cannot paint over the
            // title or the buttons.
            var previewBox = new VisualElement
            {
                style =
                {
                    width = new Length(100, LengthUnit.Percent),
                    maxWidth = 300,
                    height = 300,
                    alignSelf = Align.Center,
                    marginBottom = 12,
                    overflow = Overflow.Hidden,
                    backgroundColor = Color.black,
                    borderTopLeftRadius = WalletUiTheme.RadiusMedium,
                    borderTopRightRadius = WalletUiTheme.RadiusMedium,
                    borderBottomLeftRadius = WalletUiTheme.RadiusMedium,
                    borderBottomRightRadius = WalletUiTheme.RadiusMedium
                }
            };
            preview = new Image
            {
                scaleMode = ScaleMode.ScaleToFit,
                style =
                {
                    width = new Length(100, LengthUnit.Percent),
                    height = new Length(100, LengthUnit.Percent),
                    backgroundColor = Color.black,
                    // Stay hidden until the orientation is applied so the user never sees the
                    // preview snap from raw to corrected (the box shows black until then).
                    visibility = Visibility.Hidden
                }
            };
            previewBox.Add(preview);
            panel.Add(previewBox);

            status = new Label(string.IsNullOrWhiteSpace(hintText) ? "Point the camera at the QR code." : hintText)
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    whiteSpace = WhiteSpace.Normal,
                    marginBottom = 12
                }
            };
            applyDefaultFont?.Invoke(status);
            panel.Add(status);

            var buttons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    justifyContent = Justify.Center
                }
            };
            // Optional Paste button, LEFT of Cancel, shown only when the caller asks for it. Created
            // disabled and handler-less - the scanner view enables it and wires the click ONLY while
            // the clipboard holds content that scanner accepts. Callers with their own paste UI omit it.
            pasteButton = null;
            if (withPasteButton)
            {
                pasteButton = WalletUiCommon.CreateSecondaryButton("Paste", null, 16, 36);
                pasteButton.style.minWidth = 110;
                pasteButton.style.marginRight = 8;
                buttons.Add(pasteButton);
            }

            var cancelBtn = WalletUiCommon.CreateSecondaryButton("Cancel", onCancel, 16, 36);
            cancelBtn.style.minWidth = 110;
            buttons.Add(cancelBtn);
            panel.Add(buttons);

            return panel;
        }
    }
}
