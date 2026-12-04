using System.Linq;
using PhantasmaPhoenix.Protocol;
using UnityEngine;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Formats long strings that carry no readable meaning, such as addresses and hashes, so that
    /// every screen shows them the same way.
    /// </summary>
    public static class WalletTextFormatter
    {
        /// <summary>
        /// Replaces the middle of a long value with three dots. It keeps <paramref name="head"/>
        /// characters at the start and <paramref name="tail"/> at the end. A value that is already
        /// short is returned as it is.
        /// </summary>
        public static string AbbreviateMiddle(string value, int head = 4, int tail = 4)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (value.Length <= head + tail + 3)
            {
                return value;
            }

            var prefix = value.Substring(0, head);
            var suffix = value.Substring(value.Length - tail, tail);
            return $"{prefix}...{suffix}";
        }

        /// <summary>
        /// Does what <see cref="AbbreviateMiddle"/> does, and only on a small mobile screen. On a
        /// desktop screen there is room, so the whole value is returned. Use it for text that should
        /// stay whole on a wide screen and shrink on a narrow one.
        /// </summary>
        public static string AbbreviateMiddleForDisplay(string value, int head = 4, int tail = 4)
        {
            return Application.isMobilePlatform ? AbbreviateMiddle(value, head, tail) : (value ?? string.Empty);
        }

        /// <summary>
        /// Renders a value decoded from VM storage (a token or NFT property) as a single display line.
        /// </summary>
        /// <remarks>
        /// A <see cref="VmValue"/> holds exactly one of three things: Text for a single value, Items
        /// for an array, and Fields for a struct.
        /// Reading it as a string returns Text, and Text is null for an array and for a struct. On
        /// the structured wire form that would turn a real value into an empty row, so everything
        /// shown to the user goes through this method instead.
        /// The brackets are what makes a nested value readable. Without them an array of two values
        /// and a struct with two fields look exactly the same.
        /// </remarks>
        public static string DescribeVmValue(VmValue value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            if (value.Text != null)
            {
                return value.Text;
            }

            if (value.Items != null)
            {
                return "[" + string.Join(", ", value.Items.Select(DescribeVmValue)) + "]";
            }

            if (value.Fields != null)
            {
                return "{" + string.Join(", ", value.Fields.Select(field => $"{field.Key}: {DescribeVmValue(field.Value)}")) + "}";
            }

            // A value that carries none of the three has nothing to show. That happens when the node
            // could not decode the property. An empty row is the honest answer. The word "null" is
            // not.
            return string.Empty;
        }
    }
}
