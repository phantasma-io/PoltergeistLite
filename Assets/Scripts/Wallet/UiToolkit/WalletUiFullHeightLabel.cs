using UnityEngine;
using UnityEngine.UIElements;

namespace Poltergeist.UiToolkit
{
    /// <summary>
    /// A label that always takes the full height of its text. It holds a long text inside a
    /// ScrollView, so that the ScrollView has something to scroll.
    /// </summary>
    internal sealed class WalletUiFullHeightLabel : Label
    {
        public WalletUiFullHeightLabel(string text) : base(text)
        {
        }

        /// <summary>
        /// Returns the size of the text. The height is measured with no upper limit.
        /// </summary>
        /// <remarks>
        /// The runtime panel of the wallet has no theme style sheet
        /// (see WalletUiToolkitRoot.EnsurePanelSettings). Without one, the layout measures a label
        /// inside a ScrollView with the height of the ScrollView as an upper limit. A plain label
        /// never reports more height than that limit. The box of a long text is then shorter than
        /// the text itself. The text is drawn past both edges of the box, and the ScrollView finds
        /// nothing to scroll.
        /// The default theme avoids this. It cannot be used here, because it changes the look of
        /// every control. The wallet styles its controls by hand.
        /// </remarks>
        protected override Vector2 DoMeasure(float desiredWidth, MeasureMode widthMode, float desiredHeight, MeasureMode heightMode)
        {
            if (heightMode == MeasureMode.AtMost)
            {
                heightMode = MeasureMode.Undefined;
            }

            return base.DoMeasure(desiredWidth, widthMode, desiredHeight, heightMode);
        }
    }
}
