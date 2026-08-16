using NUnit.Framework;
using System;
using System.Linq;
using System.Reflection;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers how the address of a JSON-RPC endpoint becomes the address of its structured route.
    /// The wallet reads only that form. A wrong suffix here sends every call to the old form, or
    /// nowhere at all, which is why the tests compare the exact text.
    /// </summary>
    public class SettingsExtensionTests
    {
        private static Type SettingsExtensionType => FindType("Poltergeist.SettingsExtension");

        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        private static string ToStructuredRpcUrl(string url)
        {
            Assert.NotNull(SettingsExtensionType, "Failed to resolve Poltergeist.SettingsExtension from Assembly-CSharp.");
            var method = SettingsExtensionType.GetMethod("ToStructuredRpcUrl", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(method, "Failed to find SettingsExtension.ToStructuredRpcUrl.");
            return (string)method.Invoke(null, new object[] { url });
        }

        [Test]
        public void ToStructuredRpcUrl_AppendsTheSuffixToAPlainEndpoint()
        {
            Assert.AreEqual("http://localhost:5172/rpc/v2", ToStructuredRpcUrl("http://localhost:5172/rpc"));
            Assert.AreEqual("https://devnet.phantasma.info/rpc/v2", ToStructuredRpcUrl("https://devnet.phantasma.info/rpc"));
        }

        [Test]
        public void ToStructuredRpcUrl_IgnoresATrailingSlash()
        {
            // A slash at the end survives copying from a browser. It must not produce '/rpc//v2'.
            Assert.AreEqual("http://localhost:5172/rpc/v2", ToStructuredRpcUrl("http://localhost:5172/rpc/"));
        }

        [Test]
        public void ToStructuredRpcUrl_KeepsAnEndpointThatIsAlreadyStructured()
        {
            // A user who typed the structured address himself must not end up on '/rpc/v2/v2'.
            Assert.AreEqual("http://localhost:5172/rpc/v2", ToStructuredRpcUrl("http://localhost:5172/rpc/v2"));
            Assert.AreEqual("http://localhost:5172/rpc/v2", ToStructuredRpcUrl("http://localhost:5172/rpc/v2/"));
        }

        [Test]
        public void ToStructuredRpcUrl_AppendsToAnUnrecognizedPathInsteadOfDowngrading()
        {
            // Behind a proxy nobody knows where the endpoint is mounted. The wallet still asks for
            // the structured route. A wrong address then fails where the user can see it. Keeping
            // the old route instead would spoil every property value, and nothing on screen would
            // say why.
            Assert.AreEqual("https://node.example.com/gateway/v2", ToStructuredRpcUrl("https://node.example.com/gateway"));
        }

        [Test]
        public void ToStructuredRpcUrl_LeavesEmptyInputUntouched()
        {
            // An empty value means the endpoint is not set yet. The check of the address itself
            // lives elsewhere.
            Assert.IsNull(ToStructuredRpcUrl(null));
            Assert.AreEqual(string.Empty, ToStructuredRpcUrl(string.Empty));
            Assert.AreEqual("   ", ToStructuredRpcUrl("   "));
        }

        private static bool IsValidURL(string url)
        {
            Assert.NotNull(SettingsExtensionType, "Failed to resolve Poltergeist.SettingsExtension from Assembly-CSharp.");
            var method = SettingsExtensionType.GetMethod("IsValidURL", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(method, "Failed to find SettingsExtension.IsValidURL.");
            return (bool)method.Invoke(null, new object[] { url });
        }

        [Test]
        public void IsValidURL_AcceptsHttpAndHttpsEndpoints()
        {
            Assert.IsTrue(IsValidURL("http://localhost:5172/rpc"));
            Assert.IsTrue(IsValidURL("https://devnet.phantasma.info/rpc"));
        }

        [Test]
        public void IsValidURL_RejectsNonHttpSchemes()
        {
            // This check used to be the wrong way round and let any well formed address through.
            // The wallet only talks over http and https, so everything else has to fail.
            Assert.IsFalse(IsValidURL("ftp://node.example.com/rpc"));
            Assert.IsFalse(IsValidURL("file:///etc/hosts"));
        }

        [Test]
        public void IsValidURL_RejectsDoubledPathSlashes()
        {
            // Guards against 'https://somesite//rpc', which copying and pasting produces.
            Assert.IsFalse(IsValidURL("https://somesite//rpc"));
        }

        [Test]
        public void IsValidURL_RejectsEmptyAndMalformedInput()
        {
            Assert.IsFalse(IsValidURL(null));
            Assert.IsFalse(IsValidURL(string.Empty));
            Assert.IsFalse(IsValidURL("not a url"));
        }
    }
}
