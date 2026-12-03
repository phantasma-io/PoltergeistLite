using System;
using System.Linq;
using UnityEngine;
using PhantasmaPhoenix.Link;
using PhantasmaPhoenix.Link.WebSockets;
using PhantasmaPhoenix.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PhantasmaPhoenix.Unity.Core.Logging;
using Poltergeist.Wallet;

namespace Poltergeist
{
    // Owns and hosts every Phantasma Link entry point for the wallet: the local LinkServer
    // (loopback), the v5 relay client (cross-device pairings / large payloads) and the deeplink
    // endpoint (OS intents / universal links). Lives in the scene as a singleton; socket
    // callbacks arrive on worker threads and are marshalled back to the UI thread.
    public class LinkConnectorHost : MonoBehaviour
    {
        public WalletConnector PhantasmaLink { get; private set; }
        public LinkDeeplinkEndpoint DeeplinkEndpoint { get; private set; }
        public LinkRelayClient RelayClient { get; private set; }
        public static LinkConnectorHost Instance { get; private set; }

        private LinkServer server;
        private ILinkSessionStore _sessionStore;
        private WalletLinkV5 _walletLinkV5;
        // The nexus the sessions heard of last; a reload of the node on the same nexus is no change.
        private string _announcedNexus;

        private void Start()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;

            PhantasmaLink = new WalletConnector();

            // Serve the v5 protocol on /phantasma/v5 alongside the legacy string protocol on
            // /phantasma. WalletConnector implements the clean IWalletLinkV5Ops for the v5
            // dispatcher while remaining a WalletLink for the legacy one; both reuse the same
            // internal wallet logic. Sessions persist via PlayerPrefs (spec §7 resume).
            _sessionStore = new PlayerPrefsLinkSessionStore();
            _walletLinkV5 = new WalletLinkV5(PhantasmaLink, _sessionStore, new WalletLinkV5Options
            {
                ServedTransports = ServedTransports(),
            });
            // A phone lists no loopback (spec §11), so its loopback server carries the legacy
            // protocol alone, and what the wallet serves agrees with what it lists.
            server = Application.isMobilePlatform
                ? new LinkServer(PhantasmaLink)
                : new LinkServer(PhantasmaLink, _walletLinkV5);

            var pairingStore = new PlayerPrefsLinkPairingStore();
            RelayClient = CreateRelayClient(_walletLinkV5, pairingStore);
            // The client reconnects on its own, so a refused frame or subscription has no other
            // visible symptom (spec §16). The event arrives on the UI thread.
            RelayClient.Failed += OnRelayFailed;

            // v5 deeplink endpoint (spec §17): pairing + encrypted request URLs delivered by the
            // OS (Android intents / iOS universal links). Pairings persist via PlayerPrefs. The log
            // sink mirrors the relay client's so the deeplink path is traceable in a user's
            // Player.log (it logs metadata only - never the pairing key or sealed ciphertext).
            DeeplinkEndpoint = new LinkDeeplinkEndpoint(_walletLinkV5, PhantasmaLink, pairingStore, RelayClient,
                log: message => Log.Write("Deeplink: " + message));
            Application.deepLinkActivated += OnDeepLink;
            if (!string.IsNullOrEmpty(Application.absoluteURL))
            {
                OnDeepLink(Application.absoluteURL); // cold start via a deeplink
            }

            // A start locks the wallet, so the sessions with the lifetime "session" end now (spec
            // §7). The transports are wired at this point, so the notices reach the dApps.
            _walletLinkV5.EndSessionLifetimes();
            _announcedNexus = AccountManager.Instance?.Settings?.nexusName;

            // Re-join the relay topics of persisted pairings so an already-paired dApp can reach
            // the wallet over the relay right after launch (topic mailboxes drain on subscribe,
            // covering requests published while the wallet was down).
            RelayClient.EnsureConnected();

            WireServerCallbacks();
            ConfigureEditorDeeplinkSim();

            server.Start();
        }

        // The transports this build serves (spec §6, §11). A phone has no desktop browser next to
        // it, so it lists deep links and the relay; a desktop and the Editor list loopback too.
        private static LinkTransportKind[] ServedTransports()
        {
            return Application.isMobilePlatform
                ? new[] { LinkTransportKind.Deeplink, LinkTransportKind.Relay }
                : new[] { LinkTransportKind.Loopback, LinkTransportKind.Deeplink, LinkTransportKind.Relay };
        }

        // Tells the user what the relay refused. A refused subscription ends the pairing, and so
        // does a refused frame that carried the session to the dApp: the dApp has to pair again.
        private static void OnRelayFailed(LinkRelayFailure failure)
        {
            var dapp = string.IsNullOrEmpty(failure.DappName) ? "a dApp" : $"\"{failure.DappName}\"";
            var refused = failure.Kind == LinkRelayFailureKind.SubscriptionRefused
                ? "refused the subscription of"
                : "refused a message for";
            var text = $"The Link relay {refused} {dapp} ({failure.Code}): {failure.Message}";
            if (failure.PairingEnded)
            {
                text += "\nThe pairing has ended. Pair the dApp again.";
            }
            WalletApplicationContext.Instance.Messages.Push(text, "Phantasma Link", MessageKind.Error);
        }

        // v5 relay client (spec §16): outbound WebSocket for pairings that carry a relay URL
        // (cross-device QR, big payloads). The log sink is required - the client absorbs
        // connection failures by silent reconnection, so without it a dead relay link has no
        // visible symptom in the wallet.
        private LinkRelayClient CreateRelayClient(WalletLinkV5 walletLinkV5, PlayerPrefsLinkPairingStore pairingStore)
        {
            return new LinkRelayClient(
                walletLinkV5,
                pairingStore,
                new RelayWebSocketClient(),
                action => PostToUi(action),
                reconnectDelaysMs: null,
                log: message => Log.Write("RelayClient: " + message));
        }

        private void WireServerCallbacks()
        {
            server.OnUI = action => PostToUi(action);
            server.OnMessageBack = json => IntentPluginManager.Instance.ReturnMessage(json);
            server.OnUserMessage = msg => WalletApplicationContext.Instance.Messages.Push(msg);
        }

        // Dev-only deeplink simulator: a test driver connects here and plays the OS - it sends
        // deeplink URLs (pairing / requests) and receives the response URLs the wallet would
        // otherwise hand to Application.OpenURL. Exercises the exact LinkDeeplinkEndpoint code
        // that Android/iOS feed via real intents; only the OS hop itself is simulated.
        private void ConfigureEditorDeeplinkSim()
        {
#if UNITY_EDITOR
            server.WebSocket("/phantasma/v5/deeplink-sim", socket =>
            {
                while (socket.IsOpen)
                {
                    var msg = socket.Receive();
                    if (msg.CloseStatus != WebSocketCloseStatus.None || msg.Bytes == null)
                    {
                        continue;
                    }

                    var url = System.Text.Encoding.UTF8.GetString(msg.Bytes);
                    PostToUi(() => DeeplinkEndpoint.TryHandle(url, responseUrl =>
                    {
                        try
                        {
                            socket.Send(responseUrl);
                        }
                        catch (Exception e)
                        {
                            Log.WriteWarning("deeplink-sim send failure: " + e.Message);
                        }
                    }));
                }
            });
#endif
        }

        private void OnDeepLink(string url)
        {
            PostToUi(() => DeeplinkEndpoint.TryHandle(url, responseUrl => Application.OpenURL(responseUrl)));
        }

        private void Update()
        {
            server?.Tick();
        }

        // Connects to the relay at once when the wallet comes back to the front. A connection that
        // dropped in the background waits for its reconnect timer. That pause grows to 30 s, so a
        // request the relay holds would wait as long after the user opens the wallet. A dApp's wake
        // link calls the same method. Unity also calls this with false right after Awake, before
        // Start has made the relay client.
        private void OnApplicationPause(bool paused)
        {
            if (paused || RelayClient == null)
            {
                return;
            }

            Log.Write("Resume: ensuring relay connection");
            RelayClient.EnsureConnected();
        }

        private void OnDestroy()
        {
            Application.deepLinkActivated -= OnDeepLink;
            if (RelayClient != null)
            {
                RelayClient.Failed -= OnRelayFailed;
            }
            // The endpoint listens to the dispatcher's session events; it stops with the host.
            DeeplinkEndpoint?.Dispose();
            RelayClient?.Dispose();
            server?.Stop();
            if (Instance == this)
            {
                Instance = null;
            }
        }

        // Ends the v5 Link sessions of the given account address. The account was deleted, so a
        // dApp paired with it cannot resume its session and pairs again with another account.
        public void RevokeAccountSessions(string address)
        {
            if (string.IsNullOrEmpty(address))
            {
                return;
            }

            PostToUi(() =>
            {
                if (_walletLinkV5 == null)
                {
                    return;
                }

                foreach (var session in _sessionStore.List())
                {
                    if (session.Address != address)
                    {
                        continue;
                    }

                    // The dispatcher forgets the record, tells the dApp (pha_sessionDeleted) and has
                    // the transports end the pairing of the session (spec §7). Nothing is removed here.
                    _walletLinkV5.EndSession(session.Id, LinkSessionEndReason.Revoked);
                }
            });
        }

        /// <summary>Returns the live v5 sessions, the most recently used first, for the list of
        /// connected dApps.</summary>
        public LinkSessionRecord[] ListLiveSessions()
        {
            if (_walletLinkV5 == null || _sessionStore == null)
            {
                return Array.Empty<LinkSessionRecord>();
            }

            return _sessionStore.List()
                .Where(session => _walletLinkV5.IsSessionLive(session.Id))
                .OrderByDescending(session => session.LastSeenUtc)
                .ToArray();
        }

        /// <summary>Returns how long a v5 session keeps without a request before the SDK ends it
        /// (spec §7). The wallet keeps the SDK's default. The host reads it from the v5 dispatcher,
        /// which it makes in Start.</summary>
        public TimeSpan SessionIdleTimeout => _walletLinkV5.SessionIdleTimeout;

        /// <summary>Ends one v5 session on the user's word: the dApp hears pha_sessionDeleted and
        /// the pairing of the session ends (spec §7).</summary>
        public void RevokeSession(string sessionId)
        {
            PostToUi(() => _walletLinkV5?.EndSession(sessionId, LinkSessionEndReason.Revoked));
        }

        // Ends the sessions with the lifetime "session" (spec §7). Leaving an account is a lock: the
        // sessions of the other lifetimes stay bound to their account and serve it again when it
        // is selected.
        public void OnWalletLocked()
        {
            PostToUi(() => _walletLinkV5?.EndSessionLifetimes());
        }

        // Tells the live sessions of the account that was just selected that it is selected again
        // (pha_accountsChanged, spec §7). The dispatcher reads the selected address from the
        // account's state, so this is called once that state is stored.
        public void OnAccountSelected()
        {
            PostToUi(() => _walletLinkV5?.SelectedAccountChanged());
        }

        // Tells every live session that the wallet works on another network now (pha_chainChanged,
        // spec §9.5). The wallet reloads its node for other reasons too, so only a nexus that
        // differs from the one announced last counts as a change.
        public void OnNetworkChanged(string nexus)
        {
            PostToUi(() =>
            {
                if (_walletLinkV5 == null || nexus == _announcedNexus)
                {
                    return;
                }

                _announcedNexus = nexus;
                _walletLinkV5.ChainChanged();
            });
        }

        public void OnIntentInteraction(string msg)
        {
#if UNITY_ANDROID
            PostToUi(() =>
            {
                PhantasmaLink.Execute(msg, (id, root, success) =>
                {
                    ((JObject)root)["id"] = id;
                    ((JObject)root)["success"] = success;

                    var json = root.ToString(Formatting.None);

                    try
                    {
                        IntentPluginManager.Instance.ReturnMessage(json);
                    }
                    catch (Exception e)
                    {
                        Log.WriteWarning("websocket send failure, while answering phantasma link request: " + msg + "\nExcepion: " + e.Message);
                    }
                });
            });
#endif
        }

        private static void PostToUi(Action action)
        {
            var ui = WalletUiBridge.Current;
            if (ui != null)
            {
                ui.PostToMainThread(action);
                return;
            }

            UnityTaskRunner.PostToMainThread(action);
        }
    }
}
