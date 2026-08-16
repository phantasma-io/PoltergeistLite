using NUnit.Framework;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Cryptography;
using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the stored form of the wallet list, which Poltergeist.Account writes by hand.
    /// The reader works out the version of each entry as it goes. A version 2 entry ends after
    /// `misc`. A version 3 entry adds the N3 address and a version marker after it.
    /// Real installations hold both kinds in one file, so both forms, and the two of them one after
    /// another, have to survive being written and read again. Otherwise stored wallets cannot be
    /// read at all.
    /// Account lives in Assembly-CSharp, and this test assembly cannot reference that one, so the
    /// objects are created and called through reflection, the same way WalletFeeTests does it.
    /// PlayerPrefs is never touched here on purpose. Only the serializer itself is under test.
    /// </summary>
    public class AccountSerializationTests
    {
        private static Type AccountType => AppDomain.CurrentDomain
            .GetAssemblies()
            .Select(assembly => assembly.GetType("Poltergeist.Account"))
            .FirstOrDefault(type => type != null);

        // The key the crypto tests of this project already use. Every address below is derived
        // from it, so no address in this file is written by hand and none of them can drift
        // apart from the key.
        private const string TestPrivateKeyHex = "6f6784731c4e526c97fa6a97b6f22e96f307588c5868bc2c545248bc31207eb1";

        private static readonly PhantasmaKeys TestKeys = new PhantasmaKeys(Base16.Decode(TestPrivateKeyHex));
        private static readonly string TestWif = TestKeys.ToWIF();
        private static readonly PhantasmaPhoenix.InteropChains.Legacy.Neo2.NeoKeys TestNeoKeys =
            PhantasmaPhoenix.InteropChains.Legacy.Neo2.NeoKeys.FromWIF(TestWif);

        private static object MakeAccount(string name, string neoAddressN3, int version)
        {
            Assert.NotNull(AccountType, "Failed to resolve Poltergeist.Account from Assembly-CSharp.");
            var account = Activator.CreateInstance(AccountType);
            SetField(account, "name", name);
            var platformsField = AccountType.GetField("platforms");
            platformsField.SetValue(account, Enum.ToObject(platformsField.FieldType, 1));
            SetField(account, "phaAddress", TestKeys.Address.ToString());
            SetField(account, "neoAddress", TestNeoKeys.Address);
            SetField(account, "ethAddress", PhantasmaPhoenix.InteropChains.Legacy.Ethereum.EthereumKey.FromWIF(TestWif).Address);
            SetField(account, "WIF", TestWif);
            SetField(account, "passwordProtected", false);
            SetField(account, "passwordIterations", 0);
            SetField(account, "salt", string.Empty);
            SetField(account, "iv", string.Empty);
            SetField(account, "password", string.Empty);
            SetField(account, "misc", "legacy-seed");
            SetField(account, "neoAddressN3", neoAddressN3);
            SetField(account, "version", version);
            return account;
        }

        private static void SetField(object account, string field, object value)
        {
            var info = AccountType.GetField(field);
            Assert.NotNull(info, $"Missing Account field '{field}'.");
            info.SetValue(account, value);
        }

        private static object GetField(object account, string field)
        {
            var info = AccountType.GetField(field);
            Assert.NotNull(info, $"Missing Account field '{field}'.");
            return info.GetValue(account);
        }

        private static void Serialize(object account, BinaryWriter writer)
        {
            AccountType.GetMethod("SerializeData").Invoke(account, new object[] { writer });
        }

        private static object Unserialize(BinaryReader reader)
        {
            var account = Activator.CreateInstance(AccountType);
            // UnserializeData changes the struct, so it has to be called on the boxed object and
            // that same box has to be read back. Calling it on a plain copy would throw the result
            // away.
            AccountType.GetMethod("UnserializeData").Invoke(account, new object[] { reader });
            return account;
        }

        private static object RoundTrip(params object[] accounts)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                foreach (var account in accounts)
                {
                    Serialize(account, writer);
                }
            }

            stream.Position = 0;
            using var reader = new BinaryReader(stream);
            var read = accounts.Select(_ => Unserialize(reader)).ToArray();
            return read.Length == 1 ? read[0] : (object)read;
        }

        [Test]
        public void V3Account_RoundTripsWithN3AddressAndVersion()
        {
            var restored = RoundTrip(MakeAccount("main", TestNeoKeys.AddressN3, 3));

            Assert.AreEqual("main", GetField(restored, "name"));
            Assert.AreEqual(TestNeoKeys.AddressN3, GetField(restored, "neoAddressN3"));
            Assert.AreEqual(3, GetField(restored, "version"));
            Assert.AreEqual("legacy-seed", GetField(restored, "misc"));
        }

        [Test]
        public void V3Account_RoundTripsWithEmptyN3Address()
        {
            // The form SaveAccounts now writes for an account that was imported and never opened.
            // Its version is 3, and its N3 address has not been derived yet.
            var restored = RoundTrip(MakeAccount("fresh", string.Empty, 3));

            Assert.AreEqual("fresh", GetField(restored, "name"));
            Assert.AreEqual(3, GetField(restored, "version"));
            // The SDK's VarString reads an empty string back as null. What matters here is that
            // there is no N3 address yet, not which of the two values says so.
            Assert.IsTrue(string.IsNullOrEmpty((string)GetField(restored, "neoAddressN3")));
        }

        [Test]
        public void LegacyV2Account_FallsBackToVersion2()
        {
            // An entry written before the N3 address existed ends after `misc`. The reader has to
            // notice that the tail is missing and go back. Otherwise it eats bytes that belong to
            // whatever comes after the entry.
            var restored = RoundTrip(MakeAccount("old", null, 0));

            Assert.AreEqual("old", GetField(restored, "name"));
            Assert.AreEqual(2, GetField(restored, "version"));
        }

        [Test]
        public void MixedBlob_V2EntryFollowedByV3Entry_ParsesBoth()
        {
            // This is the defect that happened. Looking for the version 3 tail of a version 2 entry
            // starts reading the name of the next entry as an N3 address. Going back has to leave
            // the stream exactly at the second entry. Otherwise every wallet after the first
            // version 2 one is lost.
            var restored = (object[])RoundTrip(
                MakeAccount("old", null, 0),
                MakeAccount("new", TestNeoKeys.AddressN3, 3));

            Assert.AreEqual("old", GetField(restored[0], "name"));
            Assert.AreEqual(2, GetField(restored[0], "version"));
            Assert.AreEqual("new", GetField(restored[1], "name"));
            Assert.AreEqual(3, GetField(restored[1], "version"));
            Assert.AreEqual(TestNeoKeys.AddressN3, GetField(restored[1], "neoAddressN3"));
        }
    }
}
