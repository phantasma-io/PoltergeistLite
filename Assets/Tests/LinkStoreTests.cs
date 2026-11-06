using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PhantasmaPhoenix.Protocol;
using UnityEngine;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the PlayerPrefs stores of the Link v5 sessions and pairings: a record keeps every
    /// property across a reload, the stores keep every record they are given, and the records of a
    /// wallet before Link 0.4.0 are cleared once. The Editor shares its PlayerPrefs with Play Mode,
    /// so each test saves the stored values first and puts them back when it is done.
    /// </summary>
    public class LinkStoreTests
    {
        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        private static Type StorageType => FindType("Poltergeist.PlayerPrefsLinkStorage");

        private static string Key(string name) => (string)StorageType.GetField(name).GetValue(null);

        private static string SessionsKey => Key("SessionsKey");
        private static string PairingsKey => Key("PairingsKey");
        private static string VersionKey => Key("VersionKey");

        /// <summary>A new store, which reads the records from PlayerPrefs on its first use.</summary>
        private static ILinkSessionStore NewSessionStore() =>
            (ILinkSessionStore)Activator.CreateInstance(FindType("Poltergeist.PlayerPrefsLinkSessionStore"));

        private static ILinkPairingStore NewPairingStore() =>
            (ILinkPairingStore)Activator.CreateInstance(FindType("Poltergeist.PlayerPrefsLinkPairingStore"));

        private readonly Dictionary<string, string> _savedStrings = new Dictionary<string, string>();
        private bool _hadVersion;
        private int _savedVersion;

        [SetUp]
        public void SaveThePrefs()
        {
            Assert.NotNull(StorageType, "Failed to resolve Poltergeist.PlayerPrefsLinkStorage from Assembly-CSharp.");
            foreach (var key in new[] { SessionsKey, PairingsKey })
            {
                _savedStrings[key] = PlayerPrefs.HasKey(key) ? PlayerPrefs.GetString(key) : null;
            }
            _hadVersion = PlayerPrefs.HasKey(VersionKey);
            _savedVersion = PlayerPrefs.GetInt(VersionKey, 0);

            // Every test starts from an installation of the current version with no records.
            PlayerPrefs.DeleteKey(SessionsKey);
            PlayerPrefs.DeleteKey(PairingsKey);
            PlayerPrefs.SetInt(VersionKey, (int)StorageType.GetField("CurrentVersion").GetValue(null));
        }

        [TearDown]
        public void RestoreThePrefs()
        {
            foreach (var entry in _savedStrings)
            {
                if (entry.Value == null)
                {
                    PlayerPrefs.DeleteKey(entry.Key);
                }
                else
                {
                    PlayerPrefs.SetString(entry.Key, entry.Value);
                }
            }
            if (_hadVersion)
            {
                PlayerPrefs.SetInt(VersionKey, _savedVersion);
            }
            else
            {
                PlayerPrefs.DeleteKey(VersionKey);
            }
            PlayerPrefs.Save();
        }

        private static byte[] Bytes(byte first) => Enumerable.Range(0, 32).Select(i => (byte)(first + i)).ToArray();

        /// <summary>Returns a session record with every property set to a value the test can
        /// recognize.</summary>
        private static LinkSessionRecord FullSession(string id)
        {
            var created = new DateTime(2026, 11, 6, 12, 0, 0, 123, DateTimeKind.Utc);
            return new LinkSessionRecord
            {
                Id = id,
                Dapp = "Example dapp",
                DappUrl = "https://dapp.example",
                DappIcon = "https://dapp.example/icon.png",
                Origin = "https://dapp.example",
                Transport = LinkTransportKind.Relay,
                Address = "P2KExampleAddress",
                Chains = new[] { "phantasma:mainnet" },
                Methods = new[] { "pha_connect", "pha_signMessage" },
                Features = new string[0],
                Lifetime = LinkSessionLifetime.OneDay,
                ExpiresUtc = created.AddDays(1),
                CreatedUtc = created,
                LastSeenUtc = created.AddMinutes(5),
                SeenRequests = new List<LinkSeenRequest> { new LinkSeenRequest { Id = "req-1", UntilUtc = created.AddMinutes(15) } },
            };
        }

        // The dispatcher checks a session's origin, transport, grants, lifetime and seen request ids.
        // A property the store drops loosens one of those checks after a restart.
        [Test]
        public void SessionStore_KeepsEveryPropertyOfARecordAcrossAReload()
        {
            var saved = FullSession("s-1");
            NewSessionStore().Save(saved);

            var loaded = NewSessionStore().Get("s-1");

            Assert.NotNull(loaded);
            Assert.AreEqual(saved.Dapp, loaded.Dapp);
            Assert.AreEqual(saved.DappUrl, loaded.DappUrl);
            Assert.AreEqual(saved.DappIcon, loaded.DappIcon);
            Assert.AreEqual(saved.Origin, loaded.Origin);
            Assert.AreEqual(saved.Transport, loaded.Transport);
            Assert.AreEqual(saved.Address, loaded.Address);
            Assert.AreEqual(saved.Chains, loaded.Chains);
            Assert.AreEqual(saved.Methods, loaded.Methods);
            Assert.AreEqual(saved.Features, loaded.Features);
            Assert.AreEqual(saved.Lifetime, loaded.Lifetime);
            Assert.AreEqual(saved.ExpiresUtc, loaded.ExpiresUtc);
            Assert.AreEqual(saved.CreatedUtc, loaded.CreatedUtc);
            Assert.AreEqual(saved.LastSeenUtc, loaded.LastSeenUtc);
            Assert.AreEqual(1, loaded.SeenRequests.Count);
            Assert.AreEqual("req-1", loaded.SeenRequests[0].Id);
            Assert.AreEqual(saved.SeenRequests[0].UntilUtc, loaded.SeenRequests[0].UntilUtc);
        }

        // The key lets the wallet read the dapp's requests, the wallet public key lets it push a
        // session again, and the session id binds the pairing to its session.
        [Test]
        public void PairingStore_KeepsEveryPropertyOfARecordAcrossAReload()
        {
            var created = new DateTime(2026, 11, 6, 12, 0, 0, 456, DateTimeKind.Utc);
            var saved = new LinkPairingRecord
            {
                Topic = "topic-1",
                Key = Bytes(1),
                CallbackUrl = "https://dapp.example/callback",
                RelayUrl = "wss://relay.example/relay",
                DappName = "Example dapp",
                DappUrl = "https://dapp.example",
                CreatedUtc = created,
                LastSeenUtc = created.AddMinutes(5),
                WalletPublicKey = Bytes(100),
                SessionId = "s-1",
            };
            NewPairingStore().Save(saved);

            var loaded = NewPairingStore().Get("topic-1");

            Assert.NotNull(loaded);
            Assert.AreEqual(saved.Key, loaded.Key);
            Assert.AreEqual(saved.CallbackUrl, loaded.CallbackUrl);
            Assert.AreEqual(saved.RelayUrl, loaded.RelayUrl);
            Assert.AreEqual(saved.DappName, loaded.DappName);
            Assert.AreEqual(saved.DappUrl, loaded.DappUrl);
            Assert.AreEqual(saved.CreatedUtc, loaded.CreatedUtc);
            Assert.AreEqual(saved.LastSeenUtc, loaded.LastSeenUtc);
            Assert.AreEqual(saved.WalletPublicKey, loaded.WalletPublicKey);
            Assert.AreEqual(saved.SessionId, loaded.SessionId);
        }

        // The number of sessions is the dispatcher's business: it evicts past its limit and tells
        // the dapp. A store that dropped records on its own would end sessions without a word.
        [Test]
        public void SessionStore_KeepsEveryRecordItIsGiven()
        {
            var store = NewSessionStore();
            for (var i = 0; i < 60; i++)
            {
                store.Save(FullSession("s-" + i));
            }

            Assert.AreEqual(60, NewSessionStore().List().Length);
        }

        [Test]
        public void PairingStore_KeepsEveryRecordItIsGiven()
        {
            var store = NewPairingStore();
            for (var i = 0; i < 60; i++)
            {
                store.Save(new LinkPairingRecord { Topic = "topic-" + i, Key = Bytes((byte)i) });
            }

            Assert.AreEqual(60, NewPairingStore().List().Length);
        }

        // A wallet before Link 0.4.0 wrote records without a version key. They are deleted at the
        // first read, and the version is stamped, so records written after that stay.
        [Test]
        public void Stores_ClearTheRecordsOfAnOlderWalletOnce()
        {
            PlayerPrefs.DeleteKey(VersionKey);
            PlayerPrefs.SetString(SessionsKey, "[{\"Id\":\"old-session\",\"Dapp\":\"Old dapp\",\"Address\":\"P2KExampleAddress\"}]");
            PlayerPrefs.SetString(PairingsKey, "[{\"Topic\":\"old-topic\",\"Key\":\"" + Convert.ToBase64String(Bytes(7)) + "\"}]");

            Assert.AreEqual(0, NewSessionStore().List().Length);
            Assert.AreEqual(0, NewPairingStore().List().Length);
            Assert.IsTrue(PlayerPrefs.HasKey(VersionKey));

            NewSessionStore().Save(FullSession("s-new"));
            Assert.NotNull(NewSessionStore().Get("s-new"));
        }
    }
}
