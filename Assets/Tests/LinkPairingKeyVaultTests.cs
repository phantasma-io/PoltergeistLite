using System;
using System.Linq;
using NUnit.Framework;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the vault of the pairing records on a platform without a key store, which is where
    /// these tests run: the records pass as they are, and a sealed text from an Android build reads
    /// as no records. The Android Keystore path runs on a device only.
    /// </summary>
    public class LinkPairingKeyVaultTests
    {
        private static Type VaultType => AppDomain.CurrentDomain
            .GetAssemblies()
            .Select(assembly => assembly.GetType("Poltergeist.LinkPairingKeyVault"))
            .FirstOrDefault(type => type != null);

        private static string Call(string method, string text)
        {
            Assert.NotNull(VaultType, "Failed to resolve Poltergeist.LinkPairingKeyVault from Assembly-CSharp.");
            return (string)VaultType.GetMethod(method).Invoke(null, new object[] { text });
        }

        [Test]
        public void WithoutAKeyStore_TheRecordsPassAsTheyAre()
        {
            Assert.AreEqual("[{\"Topic\":\"t\"}]", Call("Protect", "[{\"Topic\":\"t\"}]"));
            Assert.AreEqual("[{\"Topic\":\"t\"}]", Call("Unprotect", "[{\"Topic\":\"t\"}]"));
        }

        // A sealed text belongs to the device that sealed it. Read elsewhere, it is no records.
        [Test]
        public void WithoutAKeyStore_ASealedTextReadsAsNoRecords()
        {
            Assert.IsNull(Call("Unprotect", "keystore:AAAA"));
            Assert.IsNull(Call("Unprotect", ""));
        }
    }
}
