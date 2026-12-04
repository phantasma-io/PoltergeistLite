using System;
using System.Collections.Generic;
using PhantasmaPhoenix.Protocol;
using Poltergeist.Wallet;

namespace Poltergeist
{
    /// <summary>
    /// The words the wallet uses for a Link v5 connection: in the approval prompts and in the list
    /// of connected dApps. Both read them here, so they say the same thing.
    /// </summary>
    public static class LinkSessionText
    {
        /// <summary>The lifetimes the user can pick at an approval, in the order of the list.</summary>
        public static readonly LinkSessionLifetime[] LifetimeChoices =
        {
            LinkSessionLifetime.Always,
            LinkSessionLifetime.Session,
            LinkSessionLifetime.OneHour,
            LinkSessionLifetime.OneDay,
            LinkSessionLifetime.OneMonth,
        };

        /// <summary>The labels of <see cref="LifetimeChoices"/>, in the same order.</summary>
        /// <remarks>
        /// <see cref="LinkSessionLifetime.Always"/> has no end date, but the SDK ends a connection
        /// that the dApp does not use (spec §7). So its label is "While in use", the words of the
        /// spec, and the approvals add <see cref="IdleEndNotice"/>.
        /// </remarks>
        public static readonly string[] LifetimeLabels =
        {
            "While in use",
            "Until the wallet locks",
            "1 hour",
            "1 day",
            "30 days",
        };

        // The list starts on "While in use": the lifetime every connection had before the user
        // could choose. The SDK ends such a connection when the dApp stops using it, and the list
        // of connected dApps revokes it at any time.
        public const int DefaultLifetimeIndex = 0;

        /// <summary>
        /// Returns the sentence that the Connect and Pair approvals add: a connection that the dApp
        /// does not use for <paramref name="idleTimeout"/> ends. It holds for every lifetime
        /// (spec §7).
        /// </summary>
        public static string IdleEndNotice(TimeSpan idleTimeout)
        {
            return $"A connection that the dApp does not use for {Duration(idleTimeout)} ends.";
        }

        /// <summary>The connection a request came over, in words.</summary>
        public static string Transport(LinkTransportKind transport)
        {
            switch (transport)
            {
                case LinkTransportKind.Loopback: return "browser on this computer";
                case LinkTransportKind.Deeplink: return "app on this device (deep link)";
                case LinkTransportKind.Relay: return "relay (another device)";
                default: return transport.ToString();
            }
        }

        /// <summary>
        /// The lines every approval of a request starts with: the dApp, its site and who reports
        /// it, the account and the connection (spec §6.2, §7).
        /// </summary>
        public static string Caller(LinkCaller caller, string accountName, string accountAddress)
        {
            var lines = new List<string>
            {
                "dApp: " + NameOrNone(caller.DappName),
                SiteLine(caller.Transport, caller.Origin, caller.DappUrl),
            };

            var otherSite = DeclaredSiteDiffers(caller.Transport, caller.Origin, caller.DappUrl);
            if (otherSite != null)
            {
                lines.Add(otherSite);
            }

            lines.Add(AccountLine(accountName, accountAddress));
            lines.Add("Connection: " + Transport(caller.Transport));
            return string.Join("\n", lines);
        }

        /// <summary>
        /// The lines a pairing approval starts with. A pairing comes by a deep link or a QR code,
        /// and nothing checks what the dApp says about itself (spec §7, §15).
        /// </summary>
        public static string Pairing(LinkPairingParams pairing, string accountName, string accountAddress)
        {
            var name = string.IsNullOrEmpty(pairing.DappName) ? pairing.Topic : pairing.DappName;
            var connection = pairing.Relay != null ? "deep links and the relay" : "deep links";
            return string.Join("\n", new[]
            {
                "dApp: " + NameOrNone(name),
                DeclaredSiteLine(pairing.DappUrl),
                AccountLine(accountName, accountAddress),
                "Connection: " + connection,
            });
        }

        /// <summary>
        /// Returns the lines of a stored connection in the list of connected dApps: the site and
        /// who reported it, the account, the connection, how long it keeps, when it ends if the
        /// dApp does not use it, and the last use.
        /// </summary>
        public static string Session(LinkSessionRecord record, string accountName, TimeSpan idleTimeout)
        {
            var transport = record.Transport ?? LinkTransportKind.Loopback;
            var lines = new List<string>
            {
                SiteLine(transport, record.Origin, record.DappUrl),
                AccountLine(accountName, record.Address),
                "Connection: " + Transport(transport),
                "Keeps: " + Lifetime(record),
            };

            var idleEnd = IdleEnd(record, idleTimeout);
            if (idleEnd != null)
            {
                lines.Add("Ends if not used: " + idleEnd.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            }

            lines.Add("Last used: " + record.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            return string.Join("\n", lines);
        }

        /// <summary>Returns how long a stored connection keeps, in words, for the list of connected dApps.</summary>
        public static string Lifetime(LinkSessionRecord record)
        {
            if (record.Lifetime == LinkSessionLifetime.Session)
            {
                return "until the wallet locks";
            }

            if (record.ExpiresUtc == null)
            {
                return "while in use";
            }

            return "until " + record.ExpiresUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }

        // The SDK ends a connection that gets no request for the idle limit, counted from the last
        // request (spec §7). That end is shown only when it comes before the end of the chosen
        // lifetime. With the SDK's 7 days, a connection of one hour or one day ends by its
        // lifetime first.
        private static DateTime? IdleEnd(LinkSessionRecord record, TimeSpan idleTimeout)
        {
            var idleEnd = record.LastSeenUtc + idleTimeout;
            if (record.ExpiresUtc != null && record.ExpiresUtc.Value <= idleEnd)
            {
                return null;
            }

            return idleEnd;
        }

        // A duration in words: whole days when it is a whole number of days, hours otherwise.
        private static string Duration(TimeSpan span)
        {
            if (span.Ticks > 0 && span.Ticks % TimeSpan.TicksPerDay == 0)
            {
                var days = span.Ticks / TimeSpan.TicksPerDay;
                return days == 1 ? "1 day" : $"{days} days";
            }

            var hours = (long)Math.Ceiling(span.TotalHours);
            return hours == 1 ? "1 hour" : $"{hours} hours";
        }

        private static string NameOrNone(string name)
        {
            return string.IsNullOrEmpty(name) ? "(no name)" : name;
        }

        // Over loopback the browser sends the address of the page with the connection, and a page
        // cannot change it. A caller without one is a program on this computer, not a page. Over a
        // deep link or the relay the wallet has only what the dApp says about itself.
        private static string SiteLine(LinkTransportKind transport, string origin, string dappUrl)
        {
            if (transport != LinkTransportKind.Loopback)
            {
                return DeclaredSiteLine(string.IsNullOrEmpty(dappUrl) ? origin : dappUrl);
            }

            return origin == null
                ? "Site: unknown (a program on this computer, not a browser page)"
                : $"Site: {origin} (reported by the browser)";
        }

        private static string DeclaredSiteLine(string url)
        {
            return string.IsNullOrEmpty(url)
                ? "Site: not given by the dApp"
                : $"Site: {url} (as the dApp states it, not checked)";
        }

        // Spec §6.1: when the site the dApp states differs from the one the browser reports, the
        // approval says so.
        private static string DeclaredSiteDiffers(LinkTransportKind transport, string origin, string dappUrl)
        {
            if (transport != LinkTransportKind.Loopback || origin == null || string.IsNullOrEmpty(dappUrl))
            {
                return null;
            }

            var differs = !Uri.TryCreate(dappUrl, UriKind.Absolute, out var declared)
                || !string.Equals(declared.GetLeftPart(UriPartial.Authority).TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            return differs ? "The dApp states another site: " + dappUrl : null;
        }

        private static string AccountLine(string accountName, string accountAddress)
        {
            if (string.IsNullOrEmpty(accountAddress))
            {
                return "Account: none is open";
            }

            var shortAddress = WalletTextFormatter.AbbreviateMiddleForDisplay(accountAddress, 6, 6);
            return string.IsNullOrEmpty(accountName) ? "Account: " + shortAddress : $"Account: {accountName} ({shortAddress})";
        }
    }
}
