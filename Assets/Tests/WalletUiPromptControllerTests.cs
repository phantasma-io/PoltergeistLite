using System;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine.UIElements;

namespace Phantasma.Tests
{
    /// <summary>
    /// Covers how a prompt of the wallet ends when the user does not answer it, because another
    /// prompt replaces it.
    /// </summary>
    public class WalletUiPromptControllerTests
    {
        private static Type ControllerType => LoadedTypes.Find("Poltergeist.UiToolkit.WalletUiPromptController");
        private static Type PromptResultType => LoadedTypes.Find("Poltergeist.Wallet.PromptResult");

        // The window of a transaction result opens the explorer when it ends with the answer of
        // its View button. A new prompt used to end the open one with the answer of its own second
        // button, so a second result window opened the explorer for the first transaction, which
        // nobody asked to see. The open prompt has to end with Failure, the answer of a dismissed
        // prompt.
        [Test]
        public void ShowAsync_EndsTheReplacedPromptWithFailure()
        {
            Assert.NotNull(ControllerType, "Failed to resolve Poltergeist.UiToolkit.WalletUiPromptController from Assembly-CSharp.");
            var controller = Activator.CreateInstance(ControllerType, new VisualElement(), new VisualElement(), (Action<VisualElement>)(_ => { }), null, null);
            var viewPressed = Enum.Parse(PromptResultType, "Custom_1");

            var first = ShowResultWindow(controller, viewPressed);
            ShowResultWindow(controller, viewPressed);

            Assert.IsTrue(first.IsCompleted, "The new prompt ends the open one.");
            Assert.AreEqual("Failure", AnswerOf(first));
        }

        /// <summary>
        /// Shows a prompt with the buttons of the window of a transaction result: Close answers
        /// Success, View answers <paramref name="viewPressed"/>.
        /// </summary>
        private static Task ShowResultWindow(object controller, object viewPressed)
        {
            var success = Enum.Parse(PromptResultType, "Success");
            var arguments = new object[]
            {
                "Success", "Transaction hash", 0, 0, true, false, false, true, "Close", "View", true, string.Empty, success, viewPressed, true,
            };
            return (Task)ControllerType.GetMethod("ShowAsync").Invoke(controller, arguments);
        }

        /// <summary>Returns the name of the answer that a finished prompt gave its caller.</summary>
        private static string AnswerOf(Task prompt)
        {
            var result = prompt.GetType().GetProperty("Result").GetValue(prompt);
            return result.GetType().GetField("Item1").GetValue(result).ToString();
        }
    }
}
