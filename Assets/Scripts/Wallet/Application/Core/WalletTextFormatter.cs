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
    }
}
