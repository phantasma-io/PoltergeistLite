namespace Poltergeist.Wallet
{
    /// <summary>
    /// Represents a user-facing message that needs to be displayed by the UI.
    /// </summary>
    public readonly struct WalletUserMessage
    {
        public WalletUserMessage(string title, string body, MessageKind kind)
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Message" : title;
            Body = body ?? string.Empty;
            Kind = kind;
        }

        public string Title { get; }

        public string Body { get; }

        public MessageKind Kind { get; }
    }

    /// <summary>
    /// The messages waiting to be shown to the user. The UI takes them out one at a time.
    /// </summary>
    /// <remarks>
    /// It is a real queue on purpose. It used to hold one message only, so a second Push before the
    /// UI had run, which happens when two warnings appear in one frame, replaced the first message
    /// and said nothing.
    /// </remarks>
    public sealed class WalletMessageQueue
    {
        private readonly System.Collections.Generic.Queue<WalletUserMessage> _pending = new();

        public bool HasPending => _pending.Count > 0;

        public void Push(string body, string title = "Warning", MessageKind kind = MessageKind.Default)
        {
            _pending.Enqueue(new WalletUserMessage(title, body, kind));
        }

        public bool TryDequeue(out WalletUserMessage message)
        {
            if (_pending.Count > 0)
            {
                message = _pending.Dequeue();
                return true;
            }

            message = default;
            return false;
        }

        public void Clear()
        {
            _pending.Clear();
        }
    }
}
