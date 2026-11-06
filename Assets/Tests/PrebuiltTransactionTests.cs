using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the signing of a transaction a dApp built (Link v5, spec §9.5): the wallet adds its
    /// signature and changes nothing else, so the hash the dApp computed is the hash of what the
    /// chain receives.
    /// </summary>
    public class PrebuiltTransactionTests
    {
        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        /// <summary>Signs the way the wallet signs a dApp's transaction, with the given key.</summary>
        private static Transaction SignPrebuilt(Transaction tx, string wif, SignatureKind kind)
        {
            var type = FindType("Poltergeist.AccountManager");
            Assert.NotNull(type, "Failed to resolve Poltergeist.AccountManager from Assembly-CSharp.");
            var method = type.GetMethod("SignPrebuiltTransaction", BindingFlags.NonPublic | BindingFlags.Static);
            var signed = (byte[])method.Invoke(null, new object[] { tx, wif, kind });
            var parsed = Transaction.Unserialize(signed);
            Assert.NotNull(parsed, "The signed bytes parse as a transaction.");
            return parsed;
        }

        /// <summary>A transaction as a dApp builds it: its own expiry and its own payload.</summary>
        private static Transaction DappTransaction()
        {
            return new Transaction("testnet", "main", new byte[] { 0x01, 0x02, 0x03 }, new Timestamp(1_700_000_000), new byte[] { 0x09, 0x08 });
        }

        // The hash is computed over the transaction without its signatures. A wallet that rebuilt the
        // transaction, for example with its own expiry, would give the dApp another hash.
        [Test]
        public void SignPrebuiltTransaction_KeepsTheHashAndSignsWithThePhantasmaKey()
        {
            var keys = PhantasmaKeys.Generate();
            var tx = DappTransaction();
            var hash = tx.Hash;

            var signed = SignPrebuilt(tx, keys.ToWIF(), SignatureKind.Ed25519);

            Assert.AreEqual(hash, signed.Hash);
            Assert.AreEqual(1, signed.Signatures.Length);
            Assert.IsTrue(signed.IsSignedBy(keys.Address));
        }

        // The ECDSA kind selects the secp256k1 key of the same account (spec §9.7); the transaction
        // itself is the same.
        [Test]
        public void SignPrebuiltTransaction_KeepsTheHashWithTheSecp256k1Key()
        {
            var keys = PhantasmaKeys.Generate();
            var tx = DappTransaction();
            var hash = tx.Hash;

            var signed = SignPrebuilt(tx, keys.ToWIF(), SignatureKind.ECDSA);

            Assert.AreEqual(hash, signed.Hash);
            Assert.AreEqual(1, signed.Signatures.Length);
            Assert.AreEqual(SignatureKind.ECDSA, signed.Signatures[0].Kind);
        }

        // A dApp may sign first, for example a second party of the transaction. Its signature stays,
        // in front of the wallet's.
        [Test]
        public void SignPrebuiltTransaction_KeepsTheSignaturesTheDappAdded()
        {
            var dappKeys = PhantasmaKeys.Generate();
            var walletKeys = PhantasmaKeys.Generate();
            var tx = DappTransaction();
            tx.Sign(dappKeys);
            var hash = tx.Hash;

            var signed = SignPrebuilt(tx, walletKeys.ToWIF(), SignatureKind.Ed25519);

            Assert.AreEqual(hash, signed.Hash);
            Assert.AreEqual(2, signed.Signatures.Length);
            Assert.IsTrue(signed.Signatures[0].Verify(signed.ToByteArray(false), dappKeys.Address));
            Assert.IsTrue(signed.Signatures[1].Verify(signed.ToByteArray(false), walletKeys.Address));
        }
    }
}
