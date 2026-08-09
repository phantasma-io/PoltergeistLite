using NUnit.Framework;
using PhantasmaPhoenix.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers how a value from the VM, which is a property of a token or an NFT, becomes the line
    /// the user reads.
    /// The structured wire form delivers an array or a struct as real JSON, and neither of them
    /// carries Text. A formatter that reads only Text would therefore show a real value as an
    /// empty trait.
    /// </summary>
    public class WalletTextFormatterTests
    {
        private static Type WalletTextFormatterType => FindType("Poltergeist.Wallet.WalletTextFormatter");

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        private static string Describe(VmValue value)
        {
            Assert.NotNull(WalletTextFormatterType, "Failed to resolve Poltergeist.Wallet.WalletTextFormatter from Assembly-CSharp.");
            var method = WalletTextFormatterType.GetMethod("DescribeVmValue", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(method, "Failed to find WalletTextFormatter.DescribeVmValue.");
            return (string)method.Invoke(null, new object[] { value });
        }

        [Test]
        public void DescribeVmValue_RendersAScalarAsItsText()
        {
            // Almost every property is a single value. This is the path that must keep working when
            // the handling of arrays and structs is added around it.
            Assert.AreEqual("Ghost of the Machine", Describe(VmValue.FromText("Ghost of the Machine")));
            Assert.AreEqual("1777593600000", Describe(VmValue.FromText("1777593600000")));
        }

        [Test]
        public void DescribeVmValue_RendersNothingForAValueTheNodeCouldNotDecode()
        {
            // The node answers such a property with JSON null. The GHOST NFT keys InfoURL, attrT2
            // and attrV2 do this. It has to read as an empty trait, never as the word "null".
            Assert.AreEqual(string.Empty, Describe(null));
        }

        [Test]
        public void DescribeVmValue_RendersAnArrayWithItsElements()
        {
            var value = VmValue.FromItems(new[] { VmValue.FromText("25"), VmValue.FromText("10000") });
            Assert.AreEqual("[25, 10000]", Describe(value));
        }

        [Test]
        public void DescribeVmValue_RendersAnEmptyArrayAsEmptyBrackets()
        {
            // An empty array is a value the chain really holds. It is not a missing value, so it has
            // to stay different from the null case above.
            Assert.AreEqual("[]", Describe(VmValue.FromItems(Array.Empty<VmValue>())));
        }

        [Test]
        public void DescribeVmValue_RendersAStructAsKeyValuePairs()
        {
            var value = VmValue.FromFields(new Dictionary<string, VmValue>
            {
                { "fix", VmValue.FromText("12500000000000") }
            });
            Assert.AreEqual("{fix: 12500000000000}", Describe(value));
        }

        [Test]
        public void DescribeVmValue_RendersNestedShapes()
        {
            // This is the form SOUL really carries on the chain today. The metadata key "_ia" is an
            // array of structs. The brackets are what keeps the two levels apart on one line.
            var value = VmValue.FromItems(new[]
            {
                VmValue.FromFields(new Dictionary<string, VmValue> { { "mul", VmValue.FromText("25") } }),
                VmValue.FromFields(new Dictionary<string, VmValue> { { "fix", VmValue.FromText("12500000000000") } })
            });

            Assert.AreEqual("[{mul: 25}, {fix: 12500000000000}]", Describe(value));
        }

        [Test]
        public void DescribeVmValue_KeepsEveryFieldOfAMultiFieldStruct()
        {
            // The order of the fields comes from the node and is not checked here. The defect that
            // matters would be a field that disappears.
            var value = VmValue.FromFields(new Dictionary<string, VmValue>
            {
                { "div", VmValue.FromText("10000") },
                { "mul", VmValue.FromText("25") }
            });

            var described = Describe(value);
            Assert.IsTrue(described.Contains("div: 10000"), $"Missing the 'div' field in '{described}'.");
            Assert.IsTrue(described.Contains("mul: 25"), $"Missing the 'mul' field in '{described}'.");
        }
    }
}
