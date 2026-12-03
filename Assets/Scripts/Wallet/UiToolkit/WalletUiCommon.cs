using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;
using UnityEngine.UIElements;
using Poltergeist;
using Poltergeist.Wallet;
using PhantasmaPhoenix.Unity.Core.Logging;
using PhantasmaPhoenix.RPC.Models;

namespace Poltergeist.UiToolkit
{
    internal enum WalletUiStatusIntent
    {
        None = 0,
        TransientShort,
        TransientLong
    }

    /// <summary>
    /// Shared UI building blocks for the UITK wallet screens.
    /// Shared styling and helpers for runtime UI Toolkit screens.
    /// </summary>
    internal static class WalletUiCommon
    {
        private const string AppTitle = "Poltergeist Lite";
        private static readonly Color SoftOutlineWhite = WalletUiTheme.Hex("#dfe3f0");
        // Lazily loaded UI icons kept in Resources to share across dashboards without hard dependencies.
        private static Texture2D copyIcon;
        internal const float StatusAutoHideSeconds = 3f;
        internal const float StatusAutoHideLongSeconds = 5f;

        private sealed class StatusLabelState
        {
            public IVisualElementScheduledItem ScheduledItem;
            public int Version;
        }

        // A weak table on purpose. A status label lives as long as its screen. An ordinary
        // dictionary kept every label that ever went through UpdateStatusLabel alive, together with
        // the work scheduled for it.
        private static readonly ConditionalWeakTable<Label, StatusLabelState> StatusStates = new ConditionalWeakTable<Label, StatusLabelState>();
        internal static Texture2D CopyIcon => copyIcon ??= Resources.Load<Texture2D>("Common/Icons/copy");

        internal static HeaderElements BuildHeader(VisualElement rightContent = null)
        {
            var header = new VisualElement
            {
                style =
                {
                    minHeight = 76,
                    backgroundColor = WalletUiTheme.HeaderBackground,
                    borderLeftWidth = 0,
                    borderRightWidth = 0,
                    borderTopWidth = 0,
                    borderBottomWidth = 0,
                    borderTopLeftRadius = WalletUiTheme.RadiusMedium,
                    borderTopRightRadius = WalletUiTheme.RadiusMedium,
                    borderBottomLeftRadius = WalletUiTheme.RadiusMedium,
                    borderBottomRightRadius = WalletUiTheme.RadiusMedium,
                    paddingLeft = 18,
                    paddingRight = 18,
                    paddingTop = 8,
                    paddingBottom = 8,
                    flexDirection = FlexDirection.Column,
                    justifyContent = Justify.Center,
                    position = Position.Relative
                }
            };
            ApplyDefaultFont(header);

            var titleRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center,
                    width = new Length(100, LengthUnit.Percent)
                }
            };

            var titleGroup = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center
                }
            };

            var titleLabel = new Label(AppTitle)
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 30,
                    color = WalletUiTheme.TextPrimary,
                    unityTextAlign = TextAnchor.MiddleLeft
                }
            };
            ApplyDefaultFont(titleLabel);

            var versionLabel = new Label(BuildVersionLabel())
            {
                style =
                {
                    fontSize = 15,
                    color = WalletUiTheme.TextSecondary,
                    unityTextAlign = TextAnchor.MiddleLeft,
                    marginLeft = 10
                }
            };
            ApplyDefaultFont(versionLabel);

            titleGroup.Add(titleLabel);
            titleGroup.Add(versionLabel);

            titleRow.Add(titleGroup);

            header.Add(titleRow);

            VisualElement rightHost = null;
            if (rightContent != null)
            {
                rightHost = new VisualElement
                {
                    style =
                    {
                        position = Position.Absolute,
                        right = 16,
                        top = new Length(50, LengthUnit.Percent),
                        translate = new Translate(new Length(0, LengthUnit.Percent), new Length(-50, LengthUnit.Percent)),
                        flexDirection = FlexDirection.Row,
                        alignItems = Align.Center,
                        justifyContent = Justify.Center
                    }
                };
                ApplyDefaultFont(rightHost);
                rightHost.Add(rightContent);
                header.Add(rightHost);
            }

            return new HeaderElements(header, rightHost);
        }

        internal static SubHeaderElements BuildSubHeader(string subtitleText, string leftText = "")
        {
            const float CompactWidthThreshold = 1100f;
            var row = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.FlexStart,
                    width = new Length(100, LengthUnit.Percent),
                    marginBottom = 14,
                    position = Position.Relative
                }
            };
            ApplyDefaultFont(row);

            // Left label keeps a fixed footprint; we mirror it on the right to keep the subtitle centered without absolute positioning.
            var leftLabel = new Label(leftText ?? string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 14,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    unityTextAlign = TextAnchor.MiddleLeft,
                    minWidth = 220,
                    maxWidth = 360,
                    marginRight = 16
                }
            };
            ApplyDefaultFont(leftLabel);
            leftLabel.style.flexShrink = 0;

            var subtitleGroup = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center,
                    flexGrow = 1,
                    flexShrink = 1,
                    minWidth = 0
                }
            };

            var subtitle = new Label(subtitleText ?? string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 18,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    whiteSpace = WhiteSpace.Normal,
                    minWidth = 80,
                    maxWidth = new Length(100, LengthUnit.Percent),
                    flexShrink = 1
                }
            };
            ApplyDefaultFont(subtitle);

            var network = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 15,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    marginLeft = 8
                }
            };
            ApplyDefaultFont(network);

            subtitleGroup.Add(subtitle);
            subtitleGroup.Add(network);

            // Spacer matches left label dimensions so subtitle + badge stay centered even while RPC/network badge toggles visibility.
            var rightSpacer = new VisualElement
            {
                style =
                {
                    minWidth = leftLabel.style.minWidth,
                    maxWidth = leftLabel.style.maxWidth,
                    marginLeft = leftLabel.style.marginRight,
                    flexShrink = 0,
                    flexGrow = 0
                }
            };

            row.Add(leftLabel);
            row.Add(subtitleGroup);
            row.Add(rightSpacer);

            void ApplyLayout(float width)
            {
                var compact = !float.IsNaN(width) && width > 0f ? width < CompactWidthThreshold : IsCompactWidth(row, CompactWidthThreshold);

                if (compact)
                {
                    row.style.flexDirection = FlexDirection.Column;
                    row.style.alignItems = Align.Center;
                    row.style.justifyContent = Justify.Center;

                    leftLabel.style.minWidth = 0;
                    leftLabel.style.maxWidth = new Length(100, LengthUnit.Percent);
                    leftLabel.style.marginRight = 0;
                    leftLabel.style.marginBottom = 4;
                    leftLabel.style.unityTextAlign = TextAnchor.MiddleCenter;

                    subtitleGroup.style.flexDirection = FlexDirection.Column;
                    subtitleGroup.style.alignItems = Align.Center;
                    subtitleGroup.style.justifyContent = Justify.Center;

                    network.style.marginLeft = 0;
                    network.style.marginTop = 4;

                    rightSpacer.style.display = DisplayStyle.None;
                }
                else
                {
                    row.style.flexDirection = FlexDirection.Row;
                    row.style.alignItems = Align.Center;
                    row.style.justifyContent = Justify.FlexStart;

                    leftLabel.style.minWidth = 220;
                    leftLabel.style.maxWidth = 360;
                    leftLabel.style.marginRight = 16;
                    leftLabel.style.marginBottom = 0;
                    leftLabel.style.unityTextAlign = TextAnchor.MiddleLeft;

                    subtitleGroup.style.flexDirection = FlexDirection.Row;
                    subtitleGroup.style.alignItems = Align.Center;
                    subtitleGroup.style.justifyContent = Justify.Center;

                    network.style.marginLeft = 8;
                    network.style.marginTop = 0;

                    rightSpacer.style.minWidth = leftLabel.style.minWidth;
                    rightSpacer.style.maxWidth = leftLabel.style.maxWidth;
                    rightSpacer.style.marginLeft = leftLabel.style.marginRight;
                    rightSpacer.style.display = DisplayStyle.Flex;
                }
            }

            row.RegisterCallback<GeometryChangedEvent>(evt => ApplyLayout(evt.newRect.width));
            ApplyLayout(row.resolvedStyle.width);

            return new SubHeaderElements(row, leftLabel, subtitle, network);
        }

        /// <summary>
        /// Places the header action (e.g., Refresh) next to the network badge on compact widths.
        /// The action stays in the header on wide layouts and moves to a dedicated row below the subheader on mobile.
        /// </summary>
        internal static void EnableCompactHeaderActionRow(HeaderBlockElements headerBlock, VisualElement actionContent, float compactThreshold = 980f)
        {
            if (headerBlock?.Root == null || headerBlock.SubHeader?.Root == null || actionContent == null)
            {
                return;
            }

            var headerRoot = headerBlock.Root;
            var subHeaderRoot = headerBlock.SubHeader.Root;
            var networkLabel = headerBlock.SubHeader.NetworkLabel;

            var actionDefaultParent = actionContent.parent;
            var actionDefaultIndex = actionDefaultParent != null ? actionDefaultParent.IndexOf(actionContent) : -1;
            var networkDefaultParent = networkLabel?.parent;
            var networkDefaultIndex = networkDefaultParent != null ? networkDefaultParent.IndexOf(networkLabel) : -1;

            var headerRightHost = headerBlock.Header?.RightContentContainer;

            var compactRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.SpaceBetween,
                    width = new Length(100, LengthUnit.Percent),
                    marginTop = 2,
                    marginBottom = 6,
                    display = DisplayStyle.None
                }
            };
            ApplyDefaultFont(compactRow);

            var badgeSlot = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center,
                    flexGrow = 1,
                    flexShrink = 1,
                    minWidth = 0
                }
            };
            ApplyDefaultFont(badgeSlot);

            var actionSlot = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.FlexEnd,
                    flexGrow = 1,
                    flexShrink = 1,
                    minWidth = 0
                }
            };
            ApplyDefaultFont(actionSlot);

            compactRow.Add(badgeSlot);
            compactRow.Add(actionSlot);

            var insertIndex = headerRoot.IndexOf(subHeaderRoot);
            if (insertIndex >= 0)
            {
                headerRoot.Insert(insertIndex + 1, compactRow);
            }
            else
            {
                headerRoot.Add(compactRow);
            }

            void MoveChild(VisualElement child, VisualElement target)
            {
                if (child == null || target == null || child.parent == target)
                {
                    return;
                }

                child.RemoveFromHierarchy();
                target.Add(child);
            }

            void RestoreChild(VisualElement child, VisualElement originalParent, int originalIndex)
            {
                if (child == null || originalParent == null)
                {
                    return;
                }

                if (child.parent == originalParent)
                {
                    return;
                }

                child.RemoveFromHierarchy();
                var safeIndex = originalIndex >= 0 ? Mathf.Clamp(originalIndex, 0, originalParent.childCount) : originalParent.childCount;
                originalParent.Insert(safeIndex, child);
            }

            void ApplyLayout()
            {
                var compact = IsCompactWidth(headerRoot, compactThreshold);
                if (compact)
                {
                    compactRow.style.display = DisplayStyle.Flex;
                    if (headerRightHost != null)
                    {
                        headerRightHost.style.display = DisplayStyle.None;
                    }

                    var hasBadge = networkLabel != null && networkLabel.style.visibility != Visibility.Hidden && !string.IsNullOrWhiteSpace(networkLabel.text);
                    if (hasBadge)
                    {
                        MoveChild(networkLabel, badgeSlot);
                    }
                    badgeSlot.style.display = hasBadge ? DisplayStyle.Flex : DisplayStyle.None;

                    MoveChild(actionContent, actionSlot);
                    actionSlot.style.justifyContent = Justify.Center;
                }
                else
                {
                    compactRow.style.display = DisplayStyle.None;
                    if (headerRightHost != null)
                    {
                        headerRightHost.style.display = DisplayStyle.Flex;
                    }

                    RestoreChild(networkLabel, networkDefaultParent, networkDefaultIndex);
                    RestoreChild(actionContent, actionDefaultParent, actionDefaultIndex);
                }
            }

            headerRoot.RegisterCallback<GeometryChangedEvent>(_ => ApplyLayout());
            ApplyLayout();
        }

        // Shared status strip builder to keep status messages visually consistent across screens.
        internal static Label CreateStatusLabel(TextAnchor alignment = TextAnchor.MiddleCenter, Align alignSelf = Align.Stretch)
        {
            var statusLabel = new Label(string.Empty)
            {
                style =
                {
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 14,
                    color = WalletUiTheme.TextSecondary,
                    unityTextAlign = alignment,
                    alignSelf = alignSelf,
                    paddingLeft = 8,
                    paddingRight = 8,
                    paddingTop = 4,
                    paddingBottom = 4,
                    backgroundColor = WalletUiTheme.PanelBackground,
                    borderBottomLeftRadius = WalletUiTheme.RadiusSmall,
                    borderBottomRightRadius = WalletUiTheme.RadiusSmall,
                    borderTopLeftRadius = WalletUiTheme.RadiusSmall,
                    borderTopRightRadius = WalletUiTheme.RadiusSmall,
                    minHeight = 24,
                    marginTop = 0,
                    marginBottom = 0
                }
            };
            ApplyDefaultFont(statusLabel);
            statusLabel.style.visibility = Visibility.Hidden;
            statusLabel.style.display = DisplayStyle.Flex;
            statusLabel.style.flexShrink = 0;
            return statusLabel;
        }

        private static StatusLabelState GetStatusState(Label label)
        {
            return StatusStates.GetOrCreateValue(label);
        }

        private static void CancelScheduledClear(StatusLabelState state)
        {
            if (state?.ScheduledItem != null)
            {
                state.ScheduledItem.Pause();
                state.ScheduledItem = null;
            }
        }

        private static float GetAutoHideSeconds(WalletUiStatusIntent intent, float overrideSeconds)
        {
            if (overrideSeconds > 0f)
            {
                return overrideSeconds;
            }

            switch (intent)
            {
                case WalletUiStatusIntent.TransientShort:
                    return StatusAutoHideSeconds;
                case WalletUiStatusIntent.TransientLong:
                    return StatusAutoHideLongSeconds;
                default:
                    return 0f;
            }
        }

        internal static void UpdateStatusLabel(Label label, string text, float marginTopWhenVisible = 6f, float marginBottomWhenVisible = 10f, float autoHideSeconds = 0f, WalletUiStatusIntent intent = WalletUiStatusIntent.None)
        {
            if (label == null)
            {
                return;
            }

            var hasText = !string.IsNullOrWhiteSpace(text);
            label.text = hasText ? text : string.Empty;
            label.style.visibility = hasText ? Visibility.Visible : Visibility.Hidden;
            label.style.display = DisplayStyle.Flex;
            label.style.marginTop = hasText ? marginTopWhenVisible : 0f;
            label.style.marginBottom = hasText ? marginBottomWhenVisible : 0f;
            label.style.minHeight = hasText ? 24f : 0f;

            var state = GetStatusState(label);
            state.Version++;
            CancelScheduledClear(state);

            var resolvedAutoHide = GetAutoHideSeconds(intent, autoHideSeconds);
            if (!hasText || resolvedAutoHide <= 0f)
            {
                return;
            }

            var versionAtSchedule = state.Version;
            var delayMs = Mathf.Max(1, Mathf.RoundToInt(resolvedAutoHide * 1000f));
            state.ScheduledItem = label.schedule.Execute(() =>
            {
                if (!StatusStates.TryGetValue(label, out var currentState) || currentState.Version != versionAtSchedule)
                {
                    return;
                }

                CancelScheduledClear(currentState);
                UpdateStatusLabel(label, string.Empty, marginTopWhenVisible, marginBottomWhenVisible);
            }).StartingIn(delayMs);
        }

        // Shared header + subheader block so all screens stay consistent; callers can tweak margins for edge cases.
        internal static HeaderBlockElements BuildHeaderBlock(string subHeaderSubtitle, string subHeaderLeft = "", VisualElement rightContent = null, VisualElement middleContent = null, float headerMarginBottom = 12f, float subHeaderMarginTop = 8f, float subHeaderMarginBottom = 10f)
        {
            var container = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Column,
                    width = new Length(100, LengthUnit.Percent),
                    alignSelf = Align.Stretch
                }
            };
            ApplyDefaultFont(container);

            var header = BuildHeader(rightContent);
            header.Root.style.marginBottom = headerMarginBottom;
            header.Root.style.width = new Length(100, LengthUnit.Percent);
            header.Root.style.alignSelf = Align.Stretch;
            container.Add(header.Root);

            if (middleContent != null)
            {
                ApplyDefaultFont(middleContent);
                middleContent.style.alignSelf = Align.Center;
                container.Add(middleContent);
            }

            var subHeader = BuildSubHeader(subHeaderSubtitle, subHeaderLeft);
            subHeader.Root.style.marginTop = subHeaderMarginTop;
            subHeader.Root.style.marginBottom = subHeaderMarginBottom;
            subHeader.Root.style.width = new Length(100, LengthUnit.Percent);
            subHeader.Root.style.alignSelf = Align.Stretch;
            container.Add(subHeader.Root);

            ApplyHeaderSpacing(container, header.Root, subHeader.Root, headerMarginBottom, subHeaderMarginTop, subHeaderMarginBottom);

            return new HeaderBlockElements(container, header, subHeader);
        }

        internal static AccountInfoElements BuildAccountInfo(Action onCopy, Action onExplorer, bool showTitleRow = true)
        {
            var container = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Column,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center,
                    marginTop = 6,
                    marginBottom = 6
                }
            };
            ApplyDefaultFont(container);

            var titleRow = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center
                }
            };

            var accountLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = 16,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    unityFontStyleAndWeight = FontStyle.Bold
                }
            };
            ApplyDefaultFont(accountLabel);

            var networkLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 14,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    marginLeft = 8
                }
            };
            ApplyDefaultFont(networkLabel);

            titleRow.Add(accountLabel);
            titleRow.Add(networkLabel);
            container.Add(titleRow);
            if (!showTitleRow)
            {
                titleRow.style.display = DisplayStyle.None;
            }

            var addressLabel = new Label(string.Empty)
            {
                style =
                {
                    color = WalletUiTheme.TextSecondary,
                    fontSize = 14,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    marginTop = 2
                }
            };
            ApplyDefaultFont(addressLabel);
            container.Add(addressLabel);

            var buttons = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center,
                    marginTop = 10,
                    marginBottom = 6
                }
            };

            var copy = CreateSecondaryButton("Copy Address", onCopy, 14, 36);
            copy.style.minWidth = 140;
            buttons.Add(copy);

            var explorer = CreateSecondaryButton("Explorer", onExplorer, 14, 36);
            explorer.style.marginLeft = 10;
            explorer.style.minWidth = 140;
            buttons.Add(explorer);

            container.Add(buttons);

            return new AccountInfoElements(container, accountLabel, addressLabel, networkLabel);
        }

        private static void ApplyHeaderSpacing(VisualElement host, VisualElement headerRoot, VisualElement subHeaderRoot, float headerMarginBottom, float subHeaderMarginTop, float subHeaderMarginBottom)
        {
            const float CompactHeaderThreshold = 980f;

            void Apply()
            {
                var compact = IsCompactWidth(host ?? headerRoot, CompactHeaderThreshold);
                var marginScale = compact ? 0.35f : 1f;

                if (headerRoot != null)
                {
                    headerRoot.style.paddingTop = compact ? 3f : 8f;
                    headerRoot.style.paddingBottom = compact ? 3f : 8f;
                    headerRoot.style.minHeight = compact ? 52f : 76f;
                    headerRoot.style.marginBottom = headerMarginBottom * marginScale;
                }

                if (subHeaderRoot != null)
                {
                    subHeaderRoot.style.marginTop = subHeaderMarginTop * marginScale;
                    subHeaderRoot.style.marginBottom = subHeaderMarginBottom * marginScale;
                }
            }

            Apply();
            host?.RegisterCallback<GeometryChangedEvent>(_ => Apply());
        }

        // Unified footer builder for all screens (nav bars + main footers). Styles live only here.
        internal static VisualElement BuildFooter(out Button[] buttons, params (string text, Action onClick)[] entries)
        {
            var bar = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Column,
                    justifyContent = Justify.Center,
                    alignItems = Align.Stretch,
                    paddingTop = 14,
                    paddingBottom = 14,
                    paddingLeft = 12,
                    paddingRight = 12,
                    marginTop = 14,
                    marginBottom = 6,
                    minHeight = 72,
                    width = new Length(100, LengthUnit.Percent),
                    alignSelf = Align.Stretch,
                    backgroundColor = WalletUiTheme.HeaderBackground,
                    borderTopWidth = 1,
                    borderTopColor = WalletUiTheme.HeaderBorder,
                    borderBottomWidth = 1,
                    borderBottomColor = WalletUiTheme.HeaderBorder,
                    borderLeftWidth = 1,
                    borderLeftColor = WalletUiTheme.HeaderBorder,
                    borderRightWidth = 1,
                    borderRightColor = WalletUiTheme.HeaderBorder,
                    borderTopLeftRadius = WalletUiTheme.RadiusMedium,
                    borderTopRightRadius = WalletUiTheme.RadiusMedium,
                    borderBottomLeftRadius = WalletUiTheme.RadiusMedium,
                    borderBottomRightRadius = WalletUiTheme.RadiusMedium,
                    flexShrink = 0
                }
            };
            ApplyDefaultFont(bar);
            var footerButtons = new Button[entries.Length];
            void ApplyFooterLayout(VisualElement target)
            {
                const float CompactFooterThreshold = 980f;
                var compact = IsCompactWidth(target, CompactFooterThreshold);
                var scale = compact ? 0.5f : 1f;
                target.style.paddingTop = 14f * scale;
                target.style.paddingBottom = 14f * scale;
                target.style.marginTop = 14f * scale;
                target.style.marginBottom = 6f * scale;
                target.style.minHeight = Mathf.RoundToInt(72f * scale);

                // A narrow footer gives its buttons a smaller font and less side padding, so a
                // label such as "Balances" fits its button on a tablet.
                foreach (var footerButton in footerButtons)
                {
                    footerButton.style.fontSize = compact ? 18 : 22;
                    footerButton.style.paddingLeft = compact ? 8 : 20;
                    footerButton.style.paddingRight = compact ? 8 : 20;
                }
            }

            for (var i = 0; i < entries.Length; i++)
            {
                var (text, onClick) = entries[i];
                var btn = CreateFooterButton(text, onClick);
                btn.style.flexGrow = 1;
                btn.style.flexShrink = 1;
                btn.style.flexBasis = 0;
                btn.style.minWidth = 140;
                btn.style.marginLeft = 0;
                btn.style.marginRight = 8;
                btn.style.marginBottom = 8;
                // A label stays on one line. A word broken inside, with its last letter on the
                // next line, reads badly.
                btn.style.whiteSpace = WhiteSpace.NoWrap;
                footerButtons[i] = btn;
            }

            buttons = footerButtons;
            var buttonRow = CreateButtonRow(0f, footerButtons);
            buttonRow.style.marginTop = 0;
            buttonRow.style.marginBottom = 0;
            buttonRow.style.paddingLeft = 0;
            buttonRow.style.paddingRight = 0;
            buttonRow.style.paddingTop = 0;
            buttonRow.style.paddingBottom = 0;
            buttonRow.style.justifyContent = Justify.FlexStart;
            buttonRow.style.alignItems = Align.Center;
            buttonRow.style.width = new Length(100, LengthUnit.Percent);
            buttonRow.style.alignSelf = Align.Stretch;
            buttonRow.style.flexWrap = Wrap.Wrap;

            bar.Add(buttonRow);
            ApplyFooterLayout(bar);
            bar.RegisterCallback<GeometryChangedEvent>(_ => ApplyFooterLayout(bar));
            return bar;
        }

        internal static VisualElement BuildMainFooter(Action onNewWallet, Action onManageWallets, Action onSettings)
        {
            var platform = Application.platform;
            var newWalletLabel = platform == RuntimePlatform.Android || platform == RuntimePlatform.IPhonePlayer
                ? "New"
                : "New wallet";
            return BuildFooter(
                out _,
                (newWalletLabel, onNewWallet),
                ("Manage", onManageWallets),
                ("Settings", onSettings)
            );
        }

        internal static VisualElement BuildWalletNavBar(out Button balances, out Button history, out Button account, out Button exit, Action onBalances, Action onHistory, Action onAccount, Action onExit)
        {
            var bar = BuildFooter(
                out var buttons,
                ("Balances", onBalances),
                ("History", onHistory),
                ("Account", onAccount),
                ("Wallets", onExit)
            );

            balances = buttons.Length > 0 ? buttons[0] : null;
            history = buttons.Length > 1 ? buttons[1] : null;
            account = buttons.Length > 2 ? buttons[2] : null;
            exit = buttons.Length > 3 ? buttons[3] : null;
            return bar;
        }

        // Applies the default full-screen layout for all UITK screens to avoid drift between views.
        internal static void ConfigureScreenRoot(VisualElement root)
        {
            if (root == null)
            {
                return;
            }

            root.style.flexDirection = FlexDirection.Column;
            root.style.flexGrow = 1;
            root.style.flexShrink = 1;
            root.style.flexBasis = 0;
            root.style.width = new Length(100, LengthUnit.Percent);
            root.style.height = new Length(100, LengthUnit.Percent);
            root.style.minHeight = 0;
            root.style.minWidth = 0;
            root.style.alignItems = Align.Stretch;
            root.style.overflow = Overflow.Hidden;
        }

        // Shared content container used across screens (balances/history/accounts/settings) to keep scroll math consistent.
        internal static VisualElement CreateScreenContent(float paddingLeft = 8f, float paddingRight = 8f, float paddingTop = 0f, float paddingBottom = 0f, float maxWidth = 1680f, bool fullHeight = true, bool hiddenOverflow = true)
        {
            var content = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Column,
                    width = new Length(100, LengthUnit.Percent),
                    maxWidth = maxWidth,
                    alignSelf = Align.Center,
                    flexGrow = 1,
                    flexShrink = 1,
                    flexBasis = 0,
                    minHeight = 0,
                    paddingLeft = paddingLeft,
                    paddingRight = paddingRight,
                    paddingTop = paddingTop,
                    paddingBottom = paddingBottom
                }
            };

            if (fullHeight)
            {
                content.style.height = new Length(100, LengthUnit.Percent);
            }

            if (hiddenOverflow)
            {
                content.style.overflow = Overflow.Hidden;
            }

            ApplyDefaultFont(content);
            return content;
        }

        // Wrapper for scroll views so the footer never gets squeezed; matches the pattern proven in Settings.
        internal static VisualElement CreateScrollWrapper()
        {
            var wrapper = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Column,
                    flexGrow = 1,
                    flexShrink = 1,
                    flexBasis = 0,
                    minHeight = 0,
                    overflow = Overflow.Hidden
                }
            };
            ApplyDefaultFont(wrapper);
            return wrapper;
        }

        // Unified scroll container used by all screens (lists + forms) to keep desktop/mobile layout consistent.
        internal static VisualElement BuildScrollContainer(
            out ScrollView scrollView,
            Action<float> onScrollChanged,
            Func<bool> shouldBlockWheel = null,
            float paddingLeft = 8f,
            float paddingRight = 8f,
            float paddingTop = 8f,
            float paddingBottom = 80f,
            float marginTop = 6f,
            float marginBottom = 10f,
            float maxWidth = 1680f,
            Align alignSelf = Align.Center)
        {
            scrollView = CreateScrollView(onScrollChanged, shouldBlockWheel, paddingBottom);
            // Keep the ScrollView geometry stable: padding lives on the content container, while
            // margins/max-width live on the wrapper. This mirrors the Settings layout that does not
            // resize during scroll, and keeps the same code working on desktop and mobile.
            scrollView.style.backgroundImage = new StyleBackground();
            scrollView.style.borderTopLeftRadius = 0;
            scrollView.style.borderTopRightRadius = 0;
            scrollView.style.borderBottomLeftRadius = 0;
            scrollView.style.borderBottomRightRadius = 0;
            scrollView.style.borderLeftWidth = 0;
            scrollView.style.borderRightWidth = 0;
            scrollView.style.borderTopWidth = 0;
            scrollView.style.borderBottomWidth = 0;
            scrollView.contentContainer.style.paddingLeft = paddingLeft;
            scrollView.contentContainer.style.paddingRight = paddingRight;
            scrollView.contentContainer.style.paddingTop = paddingTop;
            if (paddingBottom > 0f)
            {
                scrollView.contentContainer.style.paddingBottom = paddingBottom;
            }
            scrollView.style.marginTop = 0;
            scrollView.style.marginBottom = 0;
            scrollView.style.alignSelf = Align.Stretch;
            scrollView.style.width = new Length(100, LengthUnit.Percent);

            ApplyDefaultFont(scrollView);

            var wrapper = CreateScrollWrapper();
            wrapper.style.marginTop = marginTop;
            wrapper.style.marginBottom = marginBottom;
            wrapper.style.alignSelf = alignSelf;
            wrapper.style.width = new Length(100, LengthUnit.Percent);
            if (maxWidth > 0f)
            {
                wrapper.style.maxWidth = maxWidth;
            }
            wrapper.Add(scrollView);
            return wrapper;
        }

        // Shared button row: always wraps on narrow widths, with uniform padding/spacing to keep layout consistent.
        internal static VisualElement CreateButtonRow(params Button[] buttons)
        {
            return CreateButtonRow(8f, buttons);
        }

        internal static VisualElement CreateButtonRow(float spacing, params Button[] buttons)
        {
            var row = new VisualElement
            {
                style =
                {
                    flexDirection = FlexDirection.Row,
                    alignItems = Align.Center,
                    justifyContent = Justify.Center,
                    alignSelf = Align.Center,
                    marginTop = 0,
                    marginBottom = 0,
                    flexWrap = Wrap.Wrap,
                    paddingLeft = 4,
                    paddingRight = 4,
                    paddingTop = 4,
                    paddingBottom = 4
                }
            };
            ApplyDefaultFont(row);

            if (buttons != null && buttons.Length > 0)
            {
                var index = 0;
                foreach (var button in buttons)
                {
                    if (button == null)
                    {
                        continue;
                    }

                    if (index > 0 && spacing > 0f)
                    {
                        button.style.marginLeft = spacing;
                    }

                    button.style.marginTop = 0;
                    button.style.marginBottom = 4;
                    button.style.alignSelf = Align.Center;
                    var minHeight = button.style.minHeight;
                    var currentMinHeight = minHeight.keyword == StyleKeyword.Undefined ? minHeight.value.value : 0f;
                    if (currentMinHeight < 32f)
                    {
                        button.style.minHeight = 32;
                    }

                    row.Add(button);
                    index++;
                }
            }

            return row;
        }

        internal static Button CreateFooterButton(string text, Action onClick)
        {
            var btn = new Button
            {
                text = text,
                style =
                {
                    backgroundColor = WalletUiTheme.SecondaryButton,
                    color = Color.white,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = 22,
                    minHeight = 56,
                    paddingLeft = 20,
                    paddingRight = 20,
                    paddingTop = 14,
                    paddingBottom = 14,
                    borderTopLeftRadius = WalletUiTheme.RadiusMedium,
                    borderTopRightRadius = WalletUiTheme.RadiusMedium,
                    borderBottomLeftRadius = WalletUiTheme.RadiusMedium,
                    borderBottomRightRadius = WalletUiTheme.RadiusMedium,
                    borderLeftWidth = 1,
                    borderRightWidth = 1,
                    borderTopWidth = 1,
                    borderBottomWidth = 1,
                    borderLeftColor = WalletUiTheme.SecondaryButtonBorder,
                    borderRightColor = WalletUiTheme.SecondaryButtonBorder,
                    borderTopColor = WalletUiTheme.SecondaryButtonBorder,
                    borderBottomColor = WalletUiTheme.SecondaryButtonBorder,
                    flexBasis = 0,
                    flexShrink = 1
                }
            };
            ApplyDefaultFont(btn);
            btn.style.unityTextAlign = TextAnchor.MiddleCenter;
            MakeButtonNonNavigable(btn);
            AttachClickDiagnostics(btn, text);
            btn.clicked += () => onClick?.Invoke();
            return btn;
        }

        internal static Button CreatePrimaryButton(string text, Action onClick, int fontSize = 16, int minHeight = 44)
        {
            var btn = new Button
            {
                text = text,
                style =
                {
                    backgroundColor = WalletUiTheme.ActionButton,
                    color = WalletUiTheme.ActionButtonText,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = fontSize,
                    minHeight = minHeight,
                    paddingLeft = 18,
                    paddingRight = 18,
                    paddingTop = 12,
                    paddingBottom = 12,
                    borderTopLeftRadius = WalletUiTheme.RadiusMedium,
                    borderTopRightRadius = WalletUiTheme.RadiusMedium,
                    borderBottomLeftRadius = WalletUiTheme.RadiusMedium,
                    borderBottomRightRadius = WalletUiTheme.RadiusMedium,
                    borderLeftWidth = 1,
                    borderRightWidth = 1,
                    borderTopWidth = 1,
                    borderBottomWidth = 1,
                    borderLeftColor = WalletUiTheme.ActionButtonBorder,
                    borderRightColor = WalletUiTheme.ActionButtonBorder,
                    borderTopColor = WalletUiTheme.ActionButtonBorder,
                    borderBottomColor = WalletUiTheme.ActionButtonBorder
                }
            };
            ApplyDefaultFont(btn);
            btn.style.unityTextAlign = TextAnchor.MiddleCenter;
            MakeButtonNonNavigable(btn);
            AttachClickDiagnostics(btn, text);
            btn.clicked += () => onClick?.Invoke();
            return btn;
        }

        internal static Button CreateOutlineButton(string text, Action onClick, int fontSize = 18, int minHeight = 44)
        {
            var btn = new Button
            {
                text = text,
                style =
                {
                    backgroundColor = Color.clear,
                    color = SoftOutlineWhite,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = fontSize,
                    minHeight = minHeight,
                    paddingLeft = 18,
                    paddingRight = 18,
                    paddingTop = 10,
                    paddingBottom = 10,
                    borderTopLeftRadius = WalletUiTheme.RadiusMedium,
                    borderTopRightRadius = WalletUiTheme.RadiusMedium,
                    borderBottomLeftRadius = WalletUiTheme.RadiusMedium,
                    borderBottomRightRadius = WalletUiTheme.RadiusMedium,
                    borderLeftWidth = 2,
                    borderRightWidth = 2,
                    borderTopWidth = 2,
                    borderBottomWidth = 2,
                    borderLeftColor = SoftOutlineWhite,
                    borderRightColor = SoftOutlineWhite,
                    borderTopColor = SoftOutlineWhite,
                    borderBottomColor = SoftOutlineWhite
                }
            };
            ApplyDefaultFont(btn);
            btn.style.unityTextAlign = TextAnchor.MiddleCenter;
            MakeButtonNonNavigable(btn);
            AttachClickDiagnostics(btn, text);
            btn.clicked += () => onClick?.Invoke();
            return btn;
        }

        internal static Button CreateListActionButton(string text, Action onClick, int minWidth = 110, int minHeight = 40)
        {
            var btn = CreatePrimaryButton(text, onClick, 14, minHeight);
            btn.style.minWidth = minWidth;
            btn.style.paddingLeft = 14;
            btn.style.paddingRight = 14;
            btn.style.paddingTop = 8;
            btn.style.paddingBottom = 8;
            btn.style.borderTopLeftRadius = WalletUiTheme.RadiusSmall;
            btn.style.borderTopRightRadius = WalletUiTheme.RadiusSmall;
            btn.style.borderBottomLeftRadius = WalletUiTheme.RadiusSmall;
            btn.style.borderBottomRightRadius = WalletUiTheme.RadiusSmall;
            btn.style.unityTextAlign = TextAnchor.MiddleCenter;
            MakeButtonNonNavigable(btn);
            return btn;
        }

        internal static Button CreateSecondaryButton(string text, Action onClick, int fontSize = 14, int minHeight = 32)
        {
            var btn = new Button
            {
                text = text,
                style =
                {
                    backgroundColor = WalletUiTheme.SecondaryButton,
                    color = Color.white,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    fontSize = fontSize,
                    minHeight = minHeight,
                    paddingLeft = 14,
                    paddingRight = 14,
                    paddingTop = 8,
                    paddingBottom = 8,
                    borderTopLeftRadius = WalletUiTheme.RadiusSmall,
                    borderTopRightRadius = WalletUiTheme.RadiusSmall,
                    borderBottomLeftRadius = WalletUiTheme.RadiusSmall,
                    borderBottomRightRadius = WalletUiTheme.RadiusSmall,
                    borderLeftWidth = 1,
                    borderRightWidth = 1,
                    borderTopWidth = 1,
                    borderBottomWidth = 1,
                    borderLeftColor = WalletUiTheme.SecondaryButtonBorder,
                    borderRightColor = WalletUiTheme.SecondaryButtonBorder,
                    borderTopColor = WalletUiTheme.SecondaryButtonBorder,
                    borderBottomColor = WalletUiTheme.SecondaryButtonBorder
                }
            };
            ApplyDefaultFont(btn);
            btn.style.unityTextAlign = TextAnchor.MiddleCenter;
            MakeButtonNonNavigable(btn);
            AttachClickDiagnostics(btn, text);
            btn.clicked += () => onClick?.Invoke();
            return btn;
        }

        /// <summary>
        /// Small icon-only button for compact copy/utility actions in dashboards.
        /// </summary>
        internal static Button CreateIconButton(Texture2D icon, Action onClick, int size = 28, int iconSize = 14, string tooltip = null)
        {
            var btn = new Button
            {
                style =
                {
                    width = size,
                    height = size,
                    minWidth = size,
                    minHeight = size,
                    paddingLeft = 0,
                    paddingRight = 0,
                    paddingTop = 0,
                    paddingBottom = 0,
                    backgroundColor = WalletUiTheme.SecondaryButton,
                    borderTopLeftRadius = WalletUiTheme.RadiusSmall,
                    borderTopRightRadius = WalletUiTheme.RadiusSmall,
                    borderBottomLeftRadius = WalletUiTheme.RadiusSmall,
                    borderBottomRightRadius = WalletUiTheme.RadiusSmall,
                    borderLeftWidth = 1,
                    borderRightWidth = 1,
                    borderTopWidth = 1,
                    borderBottomWidth = 1,
                    borderLeftColor = WalletUiTheme.SecondaryButtonBorder,
                    borderRightColor = WalletUiTheme.SecondaryButtonBorder,
                    borderTopColor = WalletUiTheme.SecondaryButtonBorder,
                    borderBottomColor = WalletUiTheme.SecondaryButtonBorder,
                    justifyContent = Justify.Center,
                    alignItems = Align.Center
                }
            };
            ApplyDefaultFont(btn);
            MakeButtonNonNavigable(btn);
            btn.tooltip = tooltip ?? string.Empty;
            AttachClickDiagnostics(btn, tooltip ?? "icon");
            btn.clicked += () => onClick?.Invoke();

            if (icon == null)
            {
                btn.text = "Copy";
                btn.style.color = WalletUiTheme.TextPrimary;
                btn.style.fontSize = 12;
                btn.style.unityFontStyleAndWeight = FontStyle.Bold;
                btn.style.paddingLeft = 8;
                btn.style.paddingRight = 8;
            }
            else
            {
                var image = new Image
                {
                    image = icon,
                    tintColor = WalletUiTheme.TextPrimary,
                    scaleMode = ScaleMode.ScaleToFit,
                    style =
                    {
                        width = iconSize,
                        height = iconSize
                    }
                };
                btn.Add(image);
            }

            return btn;
        }

        internal static void SetNavState(Button btn, bool isActive)
        {
            if (btn == null)
            {
                return;
            }

            btn.SetEnabled(!isActive);
            var border = isActive ? SoftOutlineWhite : WalletUiTheme.SecondaryButtonBorder;
            var borderWidth = isActive ? 2 : 1;
            btn.style.backgroundColor = WalletUiTheme.SecondaryButton;
            btn.style.color = Color.white;
            btn.style.borderLeftColor = border;
            btn.style.borderRightColor = border;
            btn.style.borderTopColor = border;
            btn.style.borderBottomColor = border;
            btn.style.borderLeftWidth = borderWidth;
            btn.style.borderRightWidth = borderWidth;
            btn.style.borderTopWidth = borderWidth;
            btn.style.borderBottomWidth = borderWidth;
        }

        // Centralized handler for modal-style Enter/Escape shortcuts to avoid duplicating hotkey wiring across dialogs.
        internal static void RegisterModalKeyHandlers(VisualElement panel, Action onPrimary, Action onSecondary = null, bool focusPanel = false)
        {
            if (panel == null || onPrimary == null)
            {
                return;
            }

            panel.focusable = true;
            panel.tabIndex = 0;
            panel.pickingMode = PickingMode.Position;

            if (focusPanel)
            {
                void FocusIfReady()
                {
                    if (panel.panel != null)
                    {
                        panel.Focus();
                    }
                }

                panel.schedule.Execute(FocusIfReady).StartingIn(30);
                panel.RegisterCallback<AttachToPanelEvent>(_ => panel.schedule.Execute(FocusIfReady).StartingIn(10));
            }

            EventCallback<KeyDownEvent> handler = null;
            handler = evt =>
            {
                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    onPrimary();
                    evt.StopImmediatePropagation();
                }
                else if (evt.keyCode == KeyCode.Escape)
                {
                    onSecondary?.Invoke();
                    evt.StopImmediatePropagation();
                }
            };

            panel.RegisterCallback(handler, TrickleDown.TrickleDown);
        }

        /// <summary>
        /// Applies enabled/disabled state and keeps text color in sync so disabled actions are visually clear.
        /// </summary>
        internal static void SetButtonEnabledVisual(Button button, bool enabled, Color? enabledColor = null, Color? disabledColor = null)
        {
            if (button == null)
            {
                return;
            }

            button.SetEnabled(enabled);

            var active = enabledColor ?? (button.style.color.keyword != StyleKeyword.Null
                ? (Color?)button.style.color.value
                : WalletUiTheme.TextPrimary);
            var inactive = disabledColor ?? WalletUiTheme.TextMuted;

            if (enabled && active.HasValue)
            {
                button.style.color = active.Value;
            }
            else
            {
                button.style.color = inactive;
            }
        }

        internal static ScrollView CreateScrollView(Action<float> onScrollChanged = null, Func<bool> shouldBlockWheel = null, float paddingBottom = 0f)
        {
            // Manual wheel handling stays here to avoid UITK ScrollView.ReadSingleLineHeight nullrefs and to keep stable offsets.
            var scroll = new ScrollView(ScrollViewMode.Vertical)
            {
                style =
                {
                    flexGrow = 1,
                    flexShrink = 1,
                    flexBasis = 0,
                    minHeight = 0,
                    backgroundColor = Color.clear,
                    overflow = Overflow.Hidden,
                    alignSelf = Align.Stretch
                }
            };
            ApplyDefaultFont(scroll);
            scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            scroll.contentContainer.style.flexDirection = FlexDirection.Column;
            scroll.contentContainer.style.alignItems = Align.Stretch;
            scroll.contentContainer.style.flexGrow = 0;
            scroll.contentContainer.style.flexShrink = 0;
            if (paddingBottom > 0f)
            {
                scroll.contentContainer.style.paddingBottom = paddingBottom;
            }

            if (scroll.verticalScroller != null)
            {
                scroll.verticalScroller.valueChanged += v => onScrollChanged?.Invoke(v);
            }

            scroll.RegisterCallback<WheelEvent>(evt =>
            {
                var focusController = scroll?.panel?.focusController;
                if (shouldBlockWheel != null && shouldBlockWheel())
                {
                    focusController?.IgnoreEvent(evt);
                    evt.StopImmediatePropagation();
                    return;
                }

                var scroller = scroll.verticalScroller;
                if (scroller == null || scroll.contentContainer == null)
                {
                    focusController?.IgnoreEvent(evt);
                    evt.StopImmediatePropagation();
                    return;
                }

                const float scrollStep = 120f;
                var delta = Mathf.Clamp(evt.delta.y, -1f, 1f);
                var low = scroller.lowValue;
                var high = scroller.highValue;
                if ((double)high <= (double)low)
                {
                    var viewportHeight = scroll.contentViewport?.worldBound.height ?? 0f;
                    var contentHeight = scroll.contentContainer.worldBound.height;
                    if (viewportHeight > 0f && contentHeight > viewportHeight)
                    {
                        high = contentHeight - viewportHeight;
                    }
                }

                if (high < low)
                {
                    high = low;
                }

                var target = Mathf.Clamp(scroller.value + delta * scrollStep, low, high);
                scroller.value = target;
                var offset = scroll.scrollOffset;
                offset.y = target;
                scroll.scrollOffset = offset;
                onScrollChanged?.Invoke(target);
                focusController?.IgnoreEvent(evt);
                evt.StopImmediatePropagation();
            }, TrickleDown.TrickleDown);

            return scroll;
        }

        // Height of the fades at the edges of a scrolled dialog text. About three lines of text.
        private const float TextScrollFadeHeight = 48f;

        /// <summary>
        /// Returns a ScrollView that holds the long text of a dialog. It is as tall as the text
        /// until the dialog reaches its height cap. Then it scrolls by touch and by the mouse
        /// wheel, like the wallet list on the main screen, and it draws no scrollbar. A fade at
        /// the top or the bottom edge shows that more text lies in that direction.
        /// The text must be a WalletUiFullHeightLabel. A plain label is cut to the height of the
        /// ScrollView, and then nothing scrolls.
        /// </summary>
        internal static ScrollView CreateTextScrollView(WalletUiFullHeightLabel text)
        {
            var scroll = CreateScrollView();
            // CreateScrollView is written for a list that fills a screen of its own: it starts at
            // a base size of zero and grows into the space it is given. A dialog is only as tall
            // as its content, so this body starts at its natural height instead, and shrinks only
            // when the dialog reaches its height cap.
            scroll.style.flexGrow = 0;
            scroll.style.flexBasis = StyleKeyword.Auto;
            scroll.style.flexShrink = 1;
            scroll.Add(text);

            // With no scrollbar, a fade over the edge where the text goes on is the sign that the
            // text scrolls. A fade is shown only when text is hidden past its edge. A text that
            // fits shows no fade, and the bottom fade disappears at the end of the text.
            var topFade = CreateTextScrollFade(WalletUiTheme.GetPanelTopFadeTexture());
            topFade.style.top = 0;
            var bottomFade = CreateTextScrollFade(WalletUiTheme.GetPanelBottomFadeTexture());
            bottomFade.style.bottom = 0;
            // hierarchy.Add puts the fades over the viewport. ScrollView.Add would put them into
            // the content, and they would scroll away with the text.
            scroll.hierarchy.Add(topFade);
            scroll.hierarchy.Add(bottomFade);

            void UpdateFades()
            {
                var hiddenHeight = scroll.contentContainer.layout.height - scroll.contentViewport.layout.height;
                var offset = scroll.scrollOffset.y;
                // Half a pixel keeps a rounding remainder from showing a fade.
                topFade.style.display = offset > 0.5f ? DisplayStyle.Flex : DisplayStyle.None;
                bottomFade.style.display = hiddenHeight - offset > 0.5f ? DisplayStyle.Flex : DisplayStyle.None;
            }

            scroll.verticalScroller.valueChanged += _ => UpdateFades();
            scroll.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => UpdateFades());
            scroll.contentContainer.RegisterCallback<GeometryChangedEvent>(_ => UpdateFades());
            return scroll;
        }

        private static VisualElement CreateTextScrollFade(Texture2D texture)
        {
            return new VisualElement
            {
                // The fade only covers the text. Touches and the wheel go through it to the text.
                pickingMode = PickingMode.Ignore,
                style =
                {
                    position = Position.Absolute,
                    left = 0,
                    right = 0,
                    height = TextScrollFadeHeight,
                    backgroundImage = new StyleBackground(texture),
                    display = DisplayStyle.None
                }
            };
        }

        /// <summary>
        /// TEMPORARY diagnostic for the lost click. Sometimes the user clicks and the wallet never
        /// acts on it. Remove this once the cause is known.
        /// </summary>
        /// <remarks>
        /// Writes a log line for each of the three stages a UI Toolkit button click goes through.
        /// The next lost click then says where it died, and nobody has to guess.
        /// No line at all means the event never reached the panel, so it was lost below UI Toolkit.
        /// A "down" line without an "up" line means the pointer capture was lost during the click.
        /// A "down" and an "up" without a "click" mean that Clickable rejected it, because the
        /// pointer left the element or the element moved away from under it.
        /// Every line also carries the length of the frame it happened on. The theory still open is
        /// that a click which starts and ends inside one long frame is never sampled. The UI
        /// framerate setting accepts values down to 1, and a frame then lasts a whole second. The
        /// log alone can now settle that theory. A manual trial cannot, because the fault only
        /// shows up now and then.
        /// The lines are written only in developer mode. The check runs for each event, not when
        /// the handler is registered, so turning developer mode on takes effect without rebuilding
        /// the screen.
        /// </remarks>
        private static void AttachClickDiagnostics(Button btn, string label)
        {
            if (btn == null)
            {
                return;
            }

            btn.RegisterCallback<PointerDownEvent>(_ => LogClickStage("down", label));
            btn.RegisterCallback<PointerUpEvent>(_ => LogClickStage("up", label));
            btn.clicked += () => LogClickStage("click", label);
        }

        private static void LogClickStage(string stage, string label)
        {
            if (AccountManager.Instance?.Settings?.devMode != true)
            {
                return;
            }

            Log.Write($"[ClickDiag] {stage} button='{label}' frame={Time.frameCount} " +
                      $"frameMs={Time.unscaledDeltaTime * 1000f:F0} t={Time.realtimeSinceStartup:F3}");
        }

        private static void MakeButtonNonNavigable(Button btn)
        {
            if (btn == null)
            {
                return;
            }

            // Disable keyboard focus to avoid hidden tab/enter activation; modal handlers manage Enter explicitly.
            btn.focusable = false;
            btn.tabIndex = -1;
            btn.pickingMode = PickingMode.Position;
        }

        // Blocks Tab navigation on a container to avoid hidden focus cycling that can trigger buttons via Enter.
        internal static EventCallback<KeyDownEvent> BlockTabNavigation(VisualElement element)
        {
            if (element == null)
            {
                return null;
            }

            EventCallback<KeyDownEvent> handler = evt =>
            {
                if (evt.keyCode == KeyCode.Tab)
                {
                    evt.StopImmediatePropagation();
                }
            };

            element.RegisterCallback(handler, TrickleDown.TrickleDown);
            return handler;
        }

        internal static void UnblockTabNavigation(VisualElement element, EventCallback<KeyDownEvent> handler)
        {
            if (element == null || handler == null)
            {
                return;
            }

            element.UnregisterCallback(handler, TrickleDown.TrickleDown);
        }

        // Logs scroll/geometry state for debugging scroll issues.
        internal static void LogScrollState(string reason, ScrollView scrollView, VisualElement root = null, VisualElement wrapper = null)
        {
            if (scrollView == null)
            {
                return;
            }

            try
            {
                var viewport = scrollView.contentViewport;
                var content = scrollView.contentContainer;
                var scroller = scrollView.verticalScroller;
                var sb = new StringBuilder();
                sb.Append("[UITK][Scroll] ").Append(reason)
                  .Append($" rootH={(root?.layout.height ?? 0f):F1}")
                  .Append($" wrapH={(wrapper?.layout.height ?? 0f):F1}")
                  .Append($" scrollH={(scrollView.layout.height):F1}")
                  .Append($" viewportH={(viewport?.layout.height ?? 0f):F1}")
                  .Append($" contentH={(content?.layout.height ?? 0f):F1}")
                  .Append($" children={content?.childCount ?? 0}")
                  .Append($" scroller=({(scroller?.value ?? 0f):F1}/{(scroller?.highValue ?? 0f):F1})")
                  .Append($" offset=({scrollView.scrollOffset.x:F1},{scrollView.scrollOffset.y:F1})");
                Log.Write(sb.ToString());
            }
            catch (Exception e)
            {
                Log.WriteWarning($"[UITK][Scroll] Failed to log '{reason}': {e.Message}");
            }
        }

        internal static void ApplyDefaultFont(VisualElement element)
        {
            var font = WalletUiTheme.DefaultFont;
            if (element == null || font == null)
            {
                return;
            }

            element.style.unityFont = font;
            element.style.unityFontDefinition = FontDefinition.FromFont(font);
        }

        internal static void ApplyNetworkBadge(Label label, string nexusName, NexusKind kind)
        {
            if (label == null)
            {
                return;
            }

            var text = BuildNetworkLabel(kind);
            if (string.IsNullOrWhiteSpace(text))
            {
                // Keep layout stable even when the badge is hidden to avoid subtitle jitter on first refresh.
                label.text = string.Empty;
                label.style.visibility = Visibility.Hidden;
                label.style.display = DisplayStyle.Flex;
                return;
            }

            var palette = GetNetworkBadgePalette(kind);
            label.text = text;
            label.style.display = DisplayStyle.Flex;
            label.style.visibility = Visibility.Visible;
            label.style.unityTextAlign = TextAnchor.MiddleCenter;
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.fontSize = 12;
            label.style.color = palette.text;
            label.style.backgroundColor = palette.background;
            label.style.borderLeftWidth = 1;
            label.style.borderRightWidth = 1;
            label.style.borderTopWidth = 1;
            label.style.borderBottomWidth = 1;
            label.style.borderLeftColor = palette.border;
            label.style.borderRightColor = palette.border;
            label.style.borderTopColor = palette.border;
            label.style.borderBottomColor = palette.border;
            label.style.borderTopLeftRadius = WalletUiTheme.RadiusSmall;
            label.style.borderTopRightRadius = WalletUiTheme.RadiusSmall;
            label.style.borderBottomLeftRadius = WalletUiTheme.RadiusSmall;
            label.style.borderBottomRightRadius = WalletUiTheme.RadiusSmall;
            label.style.paddingLeft = 10;
            label.style.paddingRight = 10;
            label.style.paddingTop = 4;
            label.style.paddingBottom = 4;
            label.style.marginLeft = 6;
            label.style.minHeight = 20;
            label.style.minWidth = 64; // Reserve width to avoid layout shifts when the badge text appears.
            label.style.whiteSpace = WhiteSpace.NoWrap;
        }

        /// <summary>
        /// Builds the unified Soul Master badge so both the balances list and token dashboard stay visually aligned.
        /// </summary>
        internal static Label CreateSoulMasterBadge(float fontSize = 16f, float paddingHorizontal = 10f, float paddingVertical = 4f)
        {
            var label = new Label("★ SM ★")
            {
                style =
                {
                    color = WalletUiTheme.TextPrimary,
                    fontSize = fontSize,
                    unityFontStyleAndWeight = FontStyle.Bold,
                    unityTextAlign = TextAnchor.MiddleCenter,
                    paddingLeft = paddingHorizontal,
                    paddingRight = paddingHorizontal,
                    paddingTop = paddingVertical,
                    paddingBottom = paddingVertical,
                    backgroundColor = Color.clear,
                    flexShrink = 0
                }
            };
            ApplyDefaultFont(label);
            label.style.minHeight = fontSize + paddingVertical * 2f;
            label.style.alignSelf = Align.Center;
            return label;
        }

        internal static bool IsSoulMaster(AccountManager accountManager)
        {
            if (accountManager == null || accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return false;
            }

            var state = accountManager.CurrentState;
            return state != null && state.flags.HasFlag(AccountFlags.Master);
        }

        internal static string BuildVersionLabel()
        {
            return Application.version;
        }

        // Applies a full-size background image without tiling to replace deprecated unityBackgroundScaleMode usage.
        internal static void ApplyBackgroundFill(VisualElement element, StyleBackground background)
        {
            if (element == null)
            {
                return;
            }

            element.style.backgroundImage = background;
            element.style.backgroundRepeat = new BackgroundRepeat(Repeat.NoRepeat, Repeat.NoRepeat);
            element.style.backgroundPositionX = new BackgroundPosition(BackgroundPositionKeyword.Center);
            element.style.backgroundPositionY = new BackgroundPosition(BackgroundPositionKeyword.Center);
            element.style.backgroundSize = new BackgroundSize(new Length(100, LengthUnit.Percent), new Length(100, LengthUnit.Percent));
        }

        // Shared card styling (background + borders) to avoid duplicating radius/border settings across screens.
        internal static void ApplyCardStyle(
            VisualElement element,
            Texture2D backgroundTexture,
            float radius = -1f,
            Color? backgroundColor = null,
            Color? borderColor = null,
            Color? topBorderColor = null,
            float borderWidth = 1f)
        {
            if (element == null)
            {
                return;
            }

            var radiusValue = radius < 0f ? WalletUiTheme.RadiusMedium : radius;
            element.style.backgroundColor = backgroundColor ?? WalletUiTheme.CardBackground;
            if (backgroundTexture != null)
            {
                ApplyBackgroundFill(element, new StyleBackground(backgroundTexture));
            }

            element.style.borderTopLeftRadius = radiusValue;
            element.style.borderTopRightRadius = radiusValue;
            element.style.borderBottomLeftRadius = radiusValue;
            element.style.borderBottomRightRadius = radiusValue;

            var sideColor = borderColor ?? WalletUiTheme.CardBorder;
            var topColor = topBorderColor ?? WalletUiTheme.HighlightEdge;

            element.style.borderLeftColor = sideColor;
            element.style.borderRightColor = sideColor;
            element.style.borderBottomColor = sideColor;
            element.style.borderTopColor = topColor;

            element.style.borderLeftWidth = borderWidth;
            element.style.borderRightWidth = borderWidth;
            element.style.borderTopWidth = borderWidth;
            element.style.borderBottomWidth = borderWidth;
        }

        internal static string BuildNetworkLabel(NexusKind kind)
        {
            switch (kind)
            {
                case NexusKind.Test_Net:
                    return "TESTNET";
                case NexusKind.Dev_Net:
                    return "DEVNET";
                case NexusKind.Local_Net:
                    return "LOCALNET";
                case NexusKind.Custom:
                    return "CUSTOM";
                default:
                    return string.Empty;
            }
        }

        private static (Color background, Color border, Color text) GetNetworkBadgePalette(NexusKind kind)
        {
            Color baseColor;
            switch (kind)
            {
                case NexusKind.Test_Net:
                    baseColor = WalletUiTheme.BadgeTestnet;
                    break;
                case NexusKind.Dev_Net:
                    baseColor = WalletUiTheme.BadgeDevnet;
                    break;
                case NexusKind.Local_Net:
                    baseColor = WalletUiTheme.BadgeLocalnet;
                    break;
                case NexusKind.Custom:
                    baseColor = WalletUiTheme.BadgeCustom;
                    break;
                default:
                    baseColor = WalletUiTheme.AccentPrimary;
                    break;
            }

            var border = Color.Lerp(baseColor, Color.white, 0.2f);
            var background = Color.Lerp(baseColor, Color.black, 0.1f);
            return (background, border, Color.white);
        }

        internal static string BuildContextSubtitle(string label, string accountName, object platform)
        {
            var name = string.IsNullOrWhiteSpace(accountName) ? "Wallet" : accountName;
            var platformText = platform?.ToString() ?? string.Empty;
            return string.IsNullOrWhiteSpace(platformText)
                ? $"{label} for {name}"
                : $"{label} for {name} @ {platformText}";
        }

        internal static bool IsCompactWidth(VisualElement element, float threshold)
        {
            var width = element?.resolvedStyle.width ?? float.NaN;
            if (!float.IsNaN(width) && width > 0f)
            {
                return width < threshold;
            }

            if (Screen.width > 0f)
            {
                return Screen.width < threshold;
            }

            return false;
        }

        internal static string AbbreviateEnd(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (maxLength <= 0 || value.Length <= maxLength)
            {
                return value;
            }

            if (maxLength <= 3)
            {
                return "...";
            }

            return value.Substring(0, maxLength - 3) + "...";
        }

        internal static VisualElement CreateModalOverlay()
        {
            var overlay = new VisualElement
            {
                style =
                {
                    position = Position.Absolute,
                    left = 0,
                    right = 0,
                    top = 0,
                    bottom = 0,
                    backgroundColor = WalletUiTheme.Overlay,
                    justifyContent = Justify.Center,
                    alignItems = Align.Center,
                    paddingLeft = 16,
                    paddingRight = 16,
                    display = DisplayStyle.None
                }
            };
            ApplyDefaultFont(overlay);
            overlay.pickingMode = PickingMode.Position;
            return overlay;
        }

        internal static VisualElement CreateModalPanel(float width = 720f, float maxWidth = 900f)
        {
            // The border, the corner radius and the background all come from ApplyCardStyle below.
            // The style block used to set them here as well, and every one of those values was
            // overwritten a moment later.
            var panel = new VisualElement
            {
                style =
                {
                    width = width,
                    maxWidth = maxWidth,
                    paddingLeft = 22,
                    paddingRight = 22,
                    paddingTop = 18,
                    paddingBottom = 18,
                    flexDirection = FlexDirection.Column,
                    alignItems = Align.Stretch
                }
            };
            ApplyDefaultFont(panel);
            ApplyCardStyle(panel, WalletUiTheme.GetPanelGradientTexture(), WalletUiTheme.RadiusLarge, WalletUiTheme.PanelBackground, WalletUiTheme.CardBorder, WalletUiTheme.HighlightEdge);
            return panel;
        }

        internal static void StyleModalInput(TextField field, bool multiline = false, int minHeight = 40)
        {
            if (field == null)
            {
                return;
            }

            var s = field.style;
            s.fontSize = 14;
            s.unityTextAlign = TextAnchor.UpperLeft;
            s.marginBottom = 12;
            s.minHeight = minHeight;
            s.paddingLeft = 10;
            s.paddingRight = 10;
            s.paddingTop = 10;
            s.paddingBottom = 10;
            s.backgroundColor = WalletUiTheme.InputBackground;
            s.color = WalletUiTheme.TextPrimary;
            s.borderLeftWidth = 1;
            s.borderRightWidth = 1;
            s.borderTopWidth = 1;
            s.borderBottomWidth = 1;
            s.borderLeftColor = WalletUiTheme.InputBorder;
            s.borderRightColor = WalletUiTheme.InputBorder;
            s.borderTopColor = WalletUiTheme.HighlightEdge;
            s.borderBottomColor = WalletUiTheme.InputBorder;
            s.borderTopLeftRadius = WalletUiTheme.RadiusSmall;
            s.borderTopRightRadius = WalletUiTheme.RadiusSmall;
            s.borderBottomLeftRadius = WalletUiTheme.RadiusSmall;
            s.borderBottomRightRadius = WalletUiTheme.RadiusSmall;
            field.multiline = multiline;
            if (!multiline)
            {
                // Clip long single-line input text so it does not paint over adjacent buttons (e.g., Paste).
                s.overflow = Overflow.Hidden;
            }
            ApplyDefaultFont(field);
            var input = field.Q<VisualElement>("unity-text-input");
            if (input != null)
            {
                input.style.minWidth = 0;
                if (!multiline)
                {
                    input.style.whiteSpace = WhiteSpace.NoWrap;
                    input.style.overflow = Overflow.Hidden;
                }
            }
        }

        internal static Color GetNetworkColor(NexusKind kind)
        {
            Color c = WalletUiTheme.AccentPrimarySoft;
            switch (kind)
            {
                case NexusKind.Test_Net:
                    ColorUtility.TryParseHtmlString("#FF8A00", out c);
                    break;
                case NexusKind.Dev_Net:
                    ColorUtility.TryParseHtmlString("#FFD247", out c);
                    break;
                case NexusKind.Local_Net:
                    ColorUtility.TryParseHtmlString("#4CAF50", out c);
                    break;
                case NexusKind.Custom:
                    ColorUtility.TryParseHtmlString("#FF6F6F", out c);
                    break;
            }

            return c;
        }
    }

    /// <summary>
    /// Flexible spacer for horizontal rows to push trailing content without repeating raw VisualElement setup.
    /// </summary>
    internal sealed class HSpacer : VisualElement
    {
        internal HSpacer()
        {
            style.flexGrow = 1;
            style.flexShrink = 1;
            style.flexBasis = 0;
            style.minHeight = 0;
            style.alignSelf = Align.Stretch;
        }
    }

    /// <summary>
    /// Flexible spacer for vertical column layouts to occupy remaining space cleanly.
    /// </summary>
    internal sealed class VSpacer : VisualElement
    {
        internal VSpacer()
        {
            style.flexGrow = 1;
            style.minHeight = 0;
        }
    }

    internal sealed class HeaderElements
    {
        internal HeaderElements(VisualElement root, VisualElement rightContentContainer)
        {
            Root = root;
            RightContentContainer = rightContentContainer;
        }

        internal VisualElement Root { get; }
        internal VisualElement RightContentContainer { get; }
    }

    internal sealed class SubHeaderElements
    {
        internal SubHeaderElements(VisualElement root, Label leftLabel, Label subtitleLabel, Label networkLabel)
        {
            Root = root;
            LeftLabel = leftLabel;
            SubtitleLabel = subtitleLabel;
            NetworkLabel = networkLabel;
        }

        internal VisualElement Root { get; }
        internal Label LeftLabel { get; }
        internal Label SubtitleLabel { get; }
        internal Label NetworkLabel { get; }
    }

    internal sealed class AccountInfoElements
    {
        internal AccountInfoElements(VisualElement root, Label accountLabel, Label addressLabel, Label networkLabel)
        {
            Root = root;
            AccountLabel = accountLabel;
            AddressLabel = addressLabel;
            NetworkLabel = networkLabel;
        }

        internal VisualElement Root { get; }
        internal Label AccountLabel { get; }
        internal Label AddressLabel { get; }
        internal Label NetworkLabel { get; }
    }

    internal sealed class HeaderBlockElements
    {
        internal HeaderBlockElements(VisualElement root, HeaderElements header, SubHeaderElements subHeader)
        {
            Root = root;
            Header = header;
            SubHeader = subHeader;
        }

        internal VisualElement Root { get; }
        internal HeaderElements Header { get; }
        internal SubHeaderElements SubHeader { get; }
    }
}
