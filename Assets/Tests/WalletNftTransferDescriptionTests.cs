using NUnit.Framework;
using PhantasmaPhoenix.Cryptography;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the text a user reads before he confirms an NFT transfer.
    /// A selection of many NFTs names the count and lists no id, because a wall of abbreviated ids
    /// pushed the destination and the fee out of the dialog. A single NFT keeps its detailed line,
    /// because there the id is short enough to check.
    /// </summary>
    public class WalletNftTransferDescriptionTests
    {
        private static Type BuilderType => FindType("Poltergeist.Wallet.WalletNftTransactionBuilder");

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        private static string Describe(string symbol, Address destination, IEnumerable<string> nftIds)
        {
            Assert.NotNull(BuilderType, "Failed to resolve Poltergeist.Wallet.WalletNftTransactionBuilder from Assembly-CSharp.");
            var builder = Activator.CreateInstance(BuilderType);
            var method = BuilderType.GetMethod("BuildTransferDescription", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(method, "Failed to find WalletNftTransactionBuilder.BuildTransferDescription.");
            var description = (string)method.Invoke(builder, new object[] { symbol, destination, nftIds });

            // AppendLine writes the line ending of the platform, so the assertions compare one form.
            return description.Replace("\r\n", "\n");
        }

        [Test]
        public void BuildTransferDescription_NamesTheCountWhenManyNftsAreSent()
        {
            var destination = PhantasmaKeys.Generate().Address;
            var nftIds = Enumerable.Range(0, 78).Select(index => (970021234542393L + index).ToString()).ToList();

            var description = Describe("BRC", destination, nftIds);

            Assert.AreEqual($"Transfer 78 BRC NFTs\nto {destination}.", description);
        }

        [Test]
        public void BuildTransferDescription_KeepsTheDetailedLineForASingleNft()
        {
            var destination = PhantasmaKeys.Generate().Address;

            var description = Describe("BRC", destination, new List<string> { "970021234542393" });

            Assert.AreEqual($"Transfer BRC NFTs\n#97002...42393\nto {destination}.", description);
        }

        [Test]
        public void BuildTransferDescription_NamesTheCountForTwoNfts()
        {
            // Two is the smallest selection that drops the ids. The boundary is worth pinning,
            // because the detailed form is kept for one NFT only.
            var destination = PhantasmaKeys.Generate().Address;
            var nftIds = new List<string> { "970021234542393", "970021234542394" };

            var description = Describe("BRC", destination, nftIds);

            Assert.AreEqual($"Transfer 2 BRC NFTs\nto {destination}.", description);
        }
    }
}
