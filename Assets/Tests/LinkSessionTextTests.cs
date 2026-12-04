using System;
using System.Linq;
using NUnit.Framework;
using PhantasmaPhoenix.Protocol;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the words of a Link v5 connection: who reports the site in an approval, the lifetime
    /// list the user picks from, and how long a stored connection keeps.
    /// </summary>
    public class LinkSessionTextTests
    {
        private static Type TextType => LoadedTypes.Find("Poltergeist.LinkSessionText");

        private static string Caller(LinkCaller caller)
        {
            Assert.NotNull(TextType, "Failed to resolve Poltergeist.LinkSessionText from Assembly-CSharp.");
            return (string)TextType.GetMethod("Caller").Invoke(null, new object[] { caller, "Main", "P2KExampleAddressExampleAddressExampleAddres" });
        }

        private static string Lifetime(LinkSessionRecord record)
        {
            Assert.NotNull(TextType, "Failed to resolve Poltergeist.LinkSessionText from Assembly-CSharp.");
            return (string)TextType.GetMethod("Lifetime").Invoke(null, new object[] { record });
        }

        private static string Session(LinkSessionRecord record, TimeSpan idleTimeout)
        {
            Assert.NotNull(TextType, "Failed to resolve Poltergeist.LinkSessionText from Assembly-CSharp.");
            return (string)TextType.GetMethod("Session").Invoke(null, new object[] { record, "Main", idleTimeout });
        }

        private static string IdleEndNotice(TimeSpan idleTimeout)
        {
            Assert.NotNull(TextType, "Failed to resolve Poltergeist.LinkSessionText from Assembly-CSharp.");
            return (string)TextType.GetMethod("IdleEndNotice").Invoke(null, new object[] { idleTimeout });
        }

        // A browser sends the address of the page with the connection, and a page cannot change it,
        // so the approval can call it reported by the browser.
        [Test]
        public void Caller_NamesTheSiteTheBrowserReports()
        {
            var text = Caller(new LinkCaller { DappName = "Example dApp", DappUrl = "https://dapp.example/app", Origin = "https://dapp.example", Transport = LinkTransportKind.Loopback });

            StringAssert.Contains("dApp: Example dApp", text);
            StringAssert.Contains("Site: https://dapp.example (reported by the browser)", text);
            StringAssert.Contains("Account: Main", text);
            StringAssert.Contains("Connection: browser on this computer", text);
            StringAssert.DoesNotContain("another site", text);
        }

        // A loopback caller without a page address is a program on this computer (spec §6.2).
        [Test]
        public void Caller_SaysWhenNoBrowserPageIsBehindTheRequest()
        {
            var text = Caller(new LinkCaller { DappName = "Some program", Origin = null, Transport = LinkTransportKind.Loopback });

            StringAssert.Contains("a program on this computer", text);
        }

        // Spec §6.1: a dApp url from another site than the browser reports is pointed out.
        [Test]
        public void Caller_SaysWhenTheDappStatesAnotherSite()
        {
            var text = Caller(new LinkCaller { DappName = "Example dApp", DappUrl = "https://other.example/app", Origin = "https://dapp.example", Transport = LinkTransportKind.Loopback });

            StringAssert.Contains("The dApp states another site: https://other.example/app", text);
        }

        // Over the relay and deep links the wallet has only what the dApp says about itself.
        [Test]
        public void Caller_ShowsARelayDappAsItStatesItself()
        {
            var text = Caller(new LinkCaller { DappName = "Phone dApp", DappUrl = "https://dapp.example", Origin = "https://dapp.example", Transport = LinkTransportKind.Relay });

            StringAssert.Contains("Site: https://dapp.example (as the dApp states it, not checked)", text);
            StringAssert.Contains("Connection: relay", text);
        }

        // The list the user picks from and the values stored with the session go together. The
        // lifetime without an end date is called "While in use", because the SDK still ends a
        // connection that the dApp does not use (spec §7).
        [Test]
        public void LifetimeLabels_MatchTheChoicesAndStartOnWhileInUse()
        {
            Assert.NotNull(TextType);
            var labels = (string[])TextType.GetField("LifetimeLabels").GetValue(null);
            var choices = (LinkSessionLifetime[])TextType.GetField("LifetimeChoices").GetValue(null);
            var defaultIndex = (int)TextType.GetField("DefaultLifetimeIndex").GetValue(null);

            Assert.AreEqual(choices.Length, labels.Length);
            Assert.AreEqual(LinkSessionLifetime.Always, choices[defaultIndex]);
            Assert.AreEqual("While in use", labels[defaultIndex]);
        }

        // The list of connected dApps says what a user needs to decide about a connection,
        // including the day it ends when the dApp sends no request: the last use plus the idle
        // limit, 2026-11-06 plus 7 days.
        [Test]
        public void Session_DescribesAStoredConnection()
        {
            var record = new LinkSessionRecord
            {
                Dapp = "Example dApp",
                DappUrl = "https://dapp.example",
                Origin = "https://dapp.example",
                Transport = LinkTransportKind.Loopback,
                Address = "P2KExampleAddressExampleAddressExampleAddres",
                Lifetime = LinkSessionLifetime.Always,
                LastSeenUtc = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc),
            };

            var text = Session(record, TimeSpan.FromDays(7));

            StringAssert.Contains("Site: https://dapp.example (reported by the browser)", text);
            StringAssert.Contains("Account: Main", text);
            StringAssert.Contains("Connection: browser on this computer", text);
            StringAssert.Contains("Keeps: while in use", text);
            StringAssert.Contains("Ends if not used: 2026-11-13", text);
            StringAssert.Contains("Last used: 2026-11-06", text);
        }

        // The idle end is shown when it comes before the end of the chosen lifetime: a connection
        // of 30 days that the dApp stops using ends on day 7, and a connection of one hour ends by
        // its lifetime first, so its text has no idle end.
        [Test]
        public void Session_ShowsTheIdleEndOnlyWhenItComesFirst()
        {
            var lastUse = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
            var month = new LinkSessionRecord { Lifetime = LinkSessionLifetime.OneMonth, LastSeenUtc = lastUse, ExpiresUtc = lastUse.AddDays(30) };
            var hour = new LinkSessionRecord { Lifetime = LinkSessionLifetime.OneHour, LastSeenUtc = lastUse, ExpiresUtc = lastUse.AddHours(1) };

            StringAssert.Contains("Ends if not used: 2026-11-13", Session(month, TimeSpan.FromDays(7)));
            StringAssert.DoesNotContain("Ends if not used", Session(hour, TimeSpan.FromDays(7)));
        }

        [Test]
        public void Lifetime_SaysHowLongAStoredConnectionKeeps()
        {
            Assert.AreEqual("until the wallet locks", Lifetime(new LinkSessionRecord { Lifetime = LinkSessionLifetime.Session }));
            Assert.AreEqual("while in use", Lifetime(new LinkSessionRecord { Lifetime = LinkSessionLifetime.Always, ExpiresUtc = null }));
            StringAssert.StartsWith("until 20", Lifetime(new LinkSessionRecord { Lifetime = LinkSessionLifetime.OneDay, ExpiresUtc = new DateTime(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc) }));
        }

        // The approvals name the idle limit in words: whole days when it is a whole number of days,
        // hours otherwise.
        [Test]
        public void IdleEndNotice_NamesTheIdleLimit()
        {
            Assert.AreEqual("A connection that the dApp does not use for 7 days ends.", IdleEndNotice(TimeSpan.FromDays(7)));
            Assert.AreEqual("A connection that the dApp does not use for 1 day ends.", IdleEndNotice(TimeSpan.FromDays(1)));
            Assert.AreEqual("A connection that the dApp does not use for 12 hours ends.", IdleEndNotice(TimeSpan.FromHours(12)));
        }
    }
}
