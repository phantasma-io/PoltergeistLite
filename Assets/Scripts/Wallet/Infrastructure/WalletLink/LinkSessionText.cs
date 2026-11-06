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
