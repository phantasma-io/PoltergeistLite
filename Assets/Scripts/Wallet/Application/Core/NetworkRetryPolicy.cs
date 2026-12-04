using System;

namespace Poltergeist.Wallet
{
    internal static class NetworkRetryPolicy
    {
        // Shared retry settings for safe network operations (read-only calls and re-broadcasts of identical signed bytes).
        public const int MaxAttempts = 3;
        public const int RetryDelaySeconds = 1;

        // The time limit for a request the wallet waits for and whose result it then shares with
        // other callers.
        // The SDK uses 0 by default, which means it waits without end. An endpoint that accepts the
        // connection and then stops answering would leave the request waiting for ever, and every
        // later caller of the same shared task would wait with it.
        // A request nobody waits for, or one that already has its own progress display, does not
        // need this limit.
        public const int BlockingRequestTimeoutSeconds = 15;

        public static int Retries => Math.Max(0, MaxAttempts - 1);
        public static TimeSpan RetryDelay => TimeSpan.FromSeconds(RetryDelaySeconds);
    }
}
