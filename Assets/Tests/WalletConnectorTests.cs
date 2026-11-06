using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the Link v5 side of the wallet connector: the answer of an operation reaches the
    /// dispatcher once, however often the flow behind it calls back.
    /// </summary>
    public class WalletConnectorTests
    {
        private static Type FindType(string fullName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Select(assembly => assembly.GetType(fullName))
                .FirstOrDefault(type => type != null);
        }

        /// <summary>Wraps a callback the way every v5 operation of the connector wraps its done.</summary>
        private static Action<string> AnswerOnce(Action<string> done)
        {
            var type = FindType("Poltergeist.WalletConnector");
            Assert.NotNull(type, "Failed to resolve Poltergeist.WalletConnector from Assembly-CSharp.");
            var connector = Activator.CreateInstance(type);
            var method = type.GetMethod("AnswerOnce", BindingFlags.NonPublic | BindingFlags.Instance)
                .MakeGenericMethod(typeof(string));
            return (Action<string>)method.Invoke(connector, new object[] { done });
        }

        // A flow that answers twice, for example a send that reports its result and then fails in
        // what it shows, must not make the dispatcher answer the dApp twice. The first answer stands.
        [Test]
        public void AnswerOnce_DeliversTheFirstAnswerAndDropsTheRest()
        {
            var answers = 0;
            string delivered = null;
            var done = AnswerOnce(result =>
            {
                answers++;
                delivered = result;
            });

            done("first");
            done("second");

            Assert.AreEqual(1, answers);
            Assert.AreEqual("first", delivered);
        }
    }
}
