using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers the Link v5 side of the wallet connector: the answer of an operation reaches the
    /// dispatcher once, however often the flow behind it calls back, and the operations that
    /// prompt the user take turns.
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

        private static Type ConnectorType => FindType("Poltergeist.WalletConnector");

        private static object NewConnector()
        {
            Assert.NotNull(ConnectorType, "Failed to resolve Poltergeist.WalletConnector from Assembly-CSharp.");
            return Activator.CreateInstance(ConnectorType);
        }

        /// <summary>Wraps a callback the way every v5 operation of the connector wraps its done. An
        /// operation that prompts the user also hands its turn on after the answer.</summary>
        private static Action<string> AnswerOnce(object connector, Action<string> done, bool prompts = false)
        {
            var method = ConnectorType.GetMethod("AnswerOnce", BindingFlags.NonPublic | BindingFlags.Instance)
                .MakeGenericMethod(typeof(string));
            return (Action<string>)method.Invoke(connector, new object[] { done, prompts });
        }

        /// <summary>Starts a prompting operation the way the connector does: at once, or after the
        /// open one has answered.</summary>
        private static void PromptInTurn(object connector, Action start)
        {
            ConnectorType.GetMethod("PromptInTurn", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(connector, new object[] { start });
        }

        private static Action<string> AnswerOnce(Action<string> done) => AnswerOnce(NewConnector(), done);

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

        // The wallet shows one prompt at a time, and a new prompt replaces the open one. A second
        // request therefore waits until the first has answered; otherwise the first dApp would get
        // "user rejected" from a prompt the user never saw to the end.
        [Test]
        public void PromptInTurn_StartsTheNextOperationAfterTheOpenOneAnswered()
        {
            var connector = NewConnector();
            Action<string> firstDone = null;
            var secondStarted = false;

            PromptInTurn(connector, () => firstDone = AnswerOnce(connector, _ => { }, prompts: true));
            PromptInTurn(connector, () => secondStarted = true);

            Assert.NotNull(firstDone, "The first operation starts at once.");
            Assert.IsFalse(secondStarted, "The second operation waits for the first answer.");

            firstDone("answered");

            Assert.IsTrue(secondStarted);
        }

        // The turn passes on only with an answer. No account manager runs in an EditMode test, so
        // the start of SignMessage throws before it asks anything. The operation still answers the
        // dApp with an internal failure, and the operation after it starts at once.
        [Test]
        public void PromptInTurn_AnOperationWhoseStartFailsStillHandsTheTurnOn()
        {
            var accountManagerType = FindType("Poltergeist.AccountManager");
            Assert.NotNull(accountManagerType, "Failed to resolve Poltergeist.AccountManager from Assembly-CSharp.");
            Assume.That(accountManagerType.GetProperty("Instance").GetValue(null), Is.Null, "The start of SignMessage throws only when no account manager runs.");

            var connector = NewConnector();
            LinkSignMessageResult answer = null;
            var secondStarted = false;

            ((IWalletLinkV5Ops)connector).SignMessage(
                new LinkCaller { DappName = "Example dApp", Transport = LinkTransportKind.Loopback },
                new byte[] { 1, 2, 3 },
                string.Empty,
                result => answer = result);
            PromptInTurn(connector, () => secondStarted = true);

            Assert.NotNull(answer, "The operation answers the dApp.");
            Assert.AreEqual(LinkFailure.Internal, answer.Failure);
            Assert.IsTrue(secondStarted, "The next operation starts at once.");
        }

        private static string DescribeUnusableDappCarbon(TxMsg txMsg)
        {
            var method = ConnectorType.GetMethod("DescribeUnusableDappCarbonTransaction", BindingFlags.NonPublic | BindingFlags.Static);
            return (string)method.Invoke(null, new object[] { txMsg });
        }

        // The wallet signs a dApp's transaction as it is (spec §9.5). The send path would stamp an
        // expiry of zero and plan the gas of an offer of zero, so such a message is refused instead.
        [Test]
        public void DescribeUnusableDappCarbonTransaction_NamesTheMissingField()
        {
            Assert.NotNull(ConnectorType, "Failed to resolve Poltergeist.WalletConnector from Assembly-CSharp.");
            Assert.AreEqual("the transaction has no expiry", DescribeUnusableDappCarbon(new TxMsg { expiry = 0, maxGas = 1 }));
            Assert.AreEqual("the transaction offers no gas", DescribeUnusableDappCarbon(new TxMsg { expiry = 1, maxGas = 0 }));
        }

        [Test]
        public void DescribeUnusableDappCarbonTransaction_PassesAPlannedMessage()
        {
            Assert.NotNull(ConnectorType, "Failed to resolve Poltergeist.WalletConnector from Assembly-CSharp.");
            Assert.IsNull(DescribeUnusableDappCarbon(new TxMsg { expiry = 1_700_000_000_000, maxGas = 10_000_000 }));
        }
    }
}
