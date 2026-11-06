using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Core.Extensions;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Cryptography.Extensions;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.Unity.Core.Logging;
using PhantasmaPhoenix.VM;
using UnityEngine;
using Poltergeist.Wallet;

namespace Poltergeist
{
    public class WalletConnector : WalletLink, IWalletLinkV5Ops
    {
        private IWalletUiBridge Ui => WalletUiBridge.Current;

        public override string Nexus => AccountManager.Instance.Settings.nexusName;
        public override string Name => "Poltergeist Lite";

        protected override WalletStatus Status => AccountManager.Instance.CurrentState != null ? WalletStatus.Ready : WalletStatus.Closed;

        public WalletConnector() : base()
        {
        }

        private void RunOnUi(Action action)
        {
            var ui = Ui;
            if (ui != null)
            {
                ui.PostToMainThread(action);
            }
            else
            {
                UnityTaskRunner.PostToMainThread(action);
            }
        }

        private Task<bool> PromptAsync(string text)
        {
            var ui = Ui;
            if (ui != null)
            {
                return ui.PromptAsync(text);
            }

            return Task.FromResult(false);
        }

        private Task<int> ChooseAsync(string text, string choiceLabel, IReadOnlyList<string> options, int defaultIndex, string confirmLabel, string cancelLabel)
        {
            var ui = Ui;
            if (ui != null)
            {
                return ui.ChooseAsync("Phantasma Link", text, choiceLabel, options, defaultIndex, confirmLabel, cancelLabel);
            }

            return Task.FromResult(-1);
        }

        /// <summary>The lines a v5 approval starts with, for the request of <paramref name="caller"/>.</summary>
        private static string CallerHeader(LinkCaller caller)
        {
            return LinkSessionText.Caller(caller, AccountNameFor(caller.Address), caller.Address);
        }

        /// <summary>Returns the name of the account with this address, or null when the wallet has none.</summary>
        private static string AccountNameFor(string address)
        {
            var accounts = AccountManager.Instance?.Accounts;
            if (accounts == null || string.IsNullOrEmpty(address))
            {
                return null;
            }

            foreach (var account in accounts)
            {
                if (account.phaAddress == address)
                {
                    return account.name;
                }
            }

            return null;
        }

        /// <summary>Puts the header of a v5 approval in front of a text. The legacy protocol has none.</summary>
        private static string WithHeader(string header, string text)
        {
            return string.IsNullOrEmpty(header) ? text : header + "\n\n" + text;
        }

        /// <summary>
        /// Returns the callback of a v5 operation wrapped the way the dispatcher needs it: the first
        /// answer reaches the dispatcher on the UI thread, which is the dispatch thread, and a later
        /// answer is dropped. The dispatcher answers the dApp from the callback, and until the
        /// answer it holds the id of the request (spec §18.2). An operation that prompts the user
        /// (<paramref name="prompts"/>) hands its turn to the next waiting operation after the answer.
        /// </summary>
        private Action<T> AnswerOnce<T>(Action<T> done, bool prompts = false)
        {
            var answered = 0;
            return result =>
            {
                if (Interlocked.Exchange(ref answered, 1) != 0)
                {
                    return;
                }
                RunOnUi(() =>
                {
                    try
                    {
                        done(result);
                    }
                    finally
                    {
                        if (prompts)
                        {
                            PromptAnswered();
                        }
                    }
                });
            };
        }

        // One Link v5 operation asks the user at a time. The wallet shows one prompt at a time, and
        // a new prompt replaces the open one, which would answer the first dApp with 4001 although
        // the user decided nothing (spec §4, §10). The requests stay independent by their ids: the
        // dispatcher waits for each answer, and a waiting operation starts when the open one has
        // answered. Both methods run on the UI thread. The turn passes on only with an answer, so
        // every operation that prompts answers an exception of its own start. An exception that left
        // the start would keep every later approval waiting until the wallet restarts.
        private readonly Queue<Action> _waitingPrompts = new Queue<Action>();
        private bool _promptOpen;

        /// <summary>Starts an operation that prompts the user, after the open one has answered.</summary>
        private void PromptInTurn(Action start)
        {
            if (_promptOpen)
            {
                _waitingPrompts.Enqueue(start);
                return;
            }

            _promptOpen = true;
            start();
        }

        /// <summary>Hands the turn to the next waiting operation, or frees it.</summary>
        private void PromptAnswered()
        {
            if (_waitingPrompts.Count > 0)
            {
                _waitingPrompts.Dequeue()();
                return;
            }

            _promptOpen = false;
        }

        private async Task<(Hash hash, TransactionResult txResult, string error)> SendDraftAsync(WalletTransactionDraft draft, bool refreshBalanceAfterConfirmation = true)
        {
            var ui = Ui;
            if (ui != null)
            {
                return await ui.SendTransactionDraftAsync(draft, refreshBalanceAfterConfirmation);
            }

            return (Hash.Null, null, "UI bridge is unavailable.");
        }

        private void ShowTxResult(Hash hash, TransactionResult txResult, string error, string successCustomMessage = null, string failureCustomMessage = null)
        {
            Ui?.TxResultMessage(hash, txResult, error, successCustomMessage, failureCustomMessage);
        }

        private Task<(string[] result, string error)> InvokeScriptOnMainAsync(string chain, byte[] script)
        {
            var tcs = new TaskCompletionSource<(string[] result, string error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUi(() =>
            {
                var ui = Ui;
                if (ui != null)
                {
                    ui.InvokeScriptAsync(chain, script).ContinueWith(task =>
                    {
                        var res = task.Result;
                        tcs.TrySetResult(res);
                    });
                }
                else
                {
                    AccountManager.Instance.InvokeScript(chain, script, (result, error) => tcs.TrySetResult((result, error)));
                }
            });
            return tcs.Task;
        }

        private Task<(bool success, string error)> WriteArchiveOnMainAsync(Hash hash, int blockIndex, byte[] data)
        {
            var tcs = new TaskCompletionSource<(bool success, string error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunOnUi(() =>
            {
                var ui = Ui;
                if (ui != null)
                {
                    ui.WriteArchiveAsync(hash, blockIndex, data).ContinueWith(task => tcs.TrySetResult(task.Result));
                }
                else
                {
                    AccountManager.Instance.WriteArchive(hash, blockIndex, data, (result, error) => tcs.TrySetResult((result, error)));
                }
            });

            return tcs.Task;
        }

        private void PushMessage(string title, string body, MessageKind kind)
        {
            WalletApplicationContext.Instance.Messages.Push(body, title, kind);
        }

        private PlatformKind RequestPlatform(string platform)
        {
            var accountManager = AccountManager.Instance;

            PlatformKind targetPlatform;

            if (!Enum.TryParse<PlatformKind>(platform, true, out targetPlatform))
            {
                return PlatformKind.None;
            }

            if (!accountManager.CurrentAccount.platforms.HasFlag(targetPlatform))
            {
                return PlatformKind.None;
            }

            if (accountManager.CurrentPlatform != targetPlatform)
            {
                accountManager.CurrentPlatform = targetPlatform;
            }

            return targetPlatform;
        }

        private void GetTransactionBySubject(string subject, int id, Action<PhantasmaPhoenix.Protocol.Transaction> callback)
        {
            var script = new ScriptBuilder().CallContract("consensus", "GetTransaction",
                AccountManager.Instance.CurrentAccount.phaAddress, subject).EndScript();

            InvokeScript("main", script, id, (result, error) =>
            {
                if (error != null)
                {
                    callback(null);
                    return;
                }

                var bytes = Base16.Decode(result[0]);
                var tx = PhantasmaPhoenix.Protocol.Transaction.Unserialize(bytes);

                callback(tx);
            });

        }

        private void GetAddressesForTransaction(string subject, int id, Action<Address[]> callback)
        {
            var script = new ScriptBuilder().CallContract("consensus", "GetAddressesForTransaction",
                AccountManager.Instance.CurrentAccount.phaAddress, subject).EndScript();

            InvokeScript("main", script, id, (result, error) =>
            {
                if (error != null)
                {
                    callback(null);
                    return;
                }

                List<Address> addresses = new List<Address>();
                foreach (var item in result)
                {
                    var bytes = Base16.Decode(item);
                    var addr = Serialization.Unserialize<VMObject>(bytes).AsAddress();
                    addresses.Add(addr);
                }

                callback(addresses.ToArray());
            });

        }

        protected override void GetAccount(string platform, int version, Action<Account, string> callback)
        {
            // RequestPlatform validates the platform and, as a side effect, already makes it the
            // wallet's current platform; None means it is unparsable or not enabled on this account.
            var targetPlatform = RequestPlatform(platform);
            if (targetPlatform == PlatformKind.None)
            {
                callback(new Account(), "Unsupported target platform: " + platform);
                return;
            }

            var state = AccountManager.Instance.CurrentState;
            if (state == null)
            {
                callback(new Account(), "not logged in");
                return;
            }

            var account = AccountManager.Instance.CurrentAccount;

            // Balances stay null until the first refresh; normalize to empty so the projection
            // below is null-safe on every protocol version (previously only the legacy branch
            // guarded this, so a v3+ query on a freshly opened account could throw).
            if (state.balances == null)
            {
                state.balances = Array.Empty<Poltergeist.Balance>();
            }

            // Version 3 of the protocol added the NFT ids of each token. Older dapps do not expect
            // that field, so it is sent from version 3 on, and older versions keep the plain
            // balance form.
            // The wallet no longer walks through whole collections, because one collection can hold
            // millions of ids. The answer therefore carries the ids the wallet has already loaded
            // for its own NFT tab and nothing more. A dapp that needs the full list reads it
            // from the public RPC itself.
            var includeIds = version >= 3;
            var balances = state.balances.Select(token =>
            {
                var balance = new Balance()
                {
                    symbol = token.Symbol,
                    value = token.Available.ToString(),
                    decimals = token.Decimals
                };

                if (includeIds)
                {
                    balance.ids = token.Fungible
                        ? Array.Empty<string>()
                        : (AccountManager.Instance.GetNfts(token.Symbol)?.Select(x => x.Id).ToArray() ?? Array.Empty<string>());
                }

                return balance;
            }).ToArray();

            var accountExport = new Account()
            {
                name = account.name,
                alias = account.name,
                address = AccountManager.Instance.MainState.address,
                balances = balances,
                // The chain stores no avatar for an account. The node filled that storage field
                // with zeros whenever it returned one, so dapps have always received an empty
                // avatar here. The field stays because the Phantasma Link account form has it.
                avatar = string.Empty,
                platform = platform,
                external = targetPlatform != PlatformKind.Phantasma ? state.address : ""
            };

            // Protocol 3 reports the Neo identity from the dedicated N3 address field.
            if (version == 3 && targetPlatform == PlatformKind.Neo)
            {
                accountExport.external = account.neoAddressN3;
            }

            callback(accountExport, null);
        }

        protected override void GetPeer(Action<string> callback)
        {
            callback(AccountManager.Instance.Settings.phantasmaRPCURL);
        }

        protected override void GetNexus(Action<string> callback)
        {
            callback(AccountManager.Instance.Settings.nexusName);
        }

        protected override void GetN3Address(Action<string> callback)
        {
            callback(AccountManager.Instance.CurrentAccount.neoAddressN3);
        }

        protected override void GetWalletVersion(Action<string> callback)
        {
            callback(Application.version.StartsWith("v")
                ? Application.version.Substring(1)
                : Application.version);
        }


        protected override void InvokeScript(string chain, byte[] script, int id, Action<string[], string> callback)
        {
            InvokeScriptOnMainAsync(chain, script).ContinueWith(task =>
            {
                var res = task.Result;
                callback(res.result, res.error);
            });
        }

        protected override void WriteArchive(Hash hash, int blockIndex, byte[] data, Action<bool, string> callback)
        {
            WriteArchiveOnMainAsync(hash, blockIndex, data).ContinueWith(task =>
            {
                var res = task.Result;
                callback(res.success, res.error);
            });
        }

        protected override void FetchAndMultiSignature(string subject, string platform, SignatureKind kind, int id, Action<bool, string> callback)
        {
            var accountManager = AccountManager.Instance;

            var targetPlatform = RequestPlatform(platform);
            if (targetPlatform == PlatformKind.None || targetPlatform == PlatformKind.Neo)
            {
                callback(false, "Unsupported platform: " + platform);
                return;
            }

            var state = AccountManager.Instance.CurrentState;
            if (state == null)
            {
                callback(false, "not logged in");
                return;
            }

            var account = AccountManager.Instance.CurrentAccount;

            RunOnUi(() =>
            {

                GetTransactionBySubject(subject, id, transaction =>
                {
                    GetAddressesForTransaction(subject, id, addresses =>
                    {
                        if (transaction.Signatures.Length >= addresses.Length)
                        {
                            callback(false, "Transaction already signed by all addresses");
                            return;
                        }

                        if (transaction.Signatures.Length + 1 == addresses.Length)
                        {
                            // Sign and Execute.
                            //SignAndExecuteTransaction();
                            return;
                        }

                        // SignTransaction and Send to Dapp
                        // SignTransactionAndSendSignature();

                        var description = $"{transaction.Hash}\n{transaction.Expiration}\n{Encoding.UTF8.GetString(transaction.Payload)}\n{Encoding.UTF8.GetString(transaction.Script)}";

                        async Task AskForSignatureAsync()
                        {
                            var consent = await PromptAsync($"The dapp wants to sign the following transaction with your {platform} keys. Accept?\n{description}");
                            WindowActivator.Instance.Restore();

                            if (!consent)
                            {
                                callback(false, "user rejected");
                                return;
                            }

                            PhantasmaPhoenix.Cryptography.Signature signature;

                            var msg = transaction.ToByteArray(false);

                            var wif = account.GetWif(AccountManager.Instance.CurrentPasswordHash);

                            switch (kind)
                            {
                                case SignatureKind.Ed25519:
                                    var phantasmaKeys = PhantasmaKeys.FromWIF(wif);
                                    signature = phantasmaKeys.Sign(msg);
                                    break;

                                case SignatureKind.ECDSA:
                                    var ethKeys = PhantasmaPhoenix.InteropChains.Legacy.Ethereum.EthereumKey.FromWIF(wif);
                                    var signatureBytes = ECDsa.Sign(msg, ethKeys.PrivateKey, ECDsaCurve.Secp256k1);
                                    signature = new ECDsaSignature(signatureBytes, ECDsaCurve.Secp256k1);
                                    break;

                                default:
                                    callback(false, kind + " signatures unsupported");
                                    return;
                            }

                            callback(true, "");
                        }

                        AskForSignatureAsync().Forget(ex => Log.WriteWarning(ex.ToString()));

                    });

                });


            });
        }

        protected override void SignTransactionSignature(PhantasmaPhoenix.Protocol.Transaction transaction, string platform, SignatureKind kind, Action<PhantasmaPhoenix.Cryptography.Signature, string> callback)
        {
            var accountManager = AccountManager.Instance;

            var targetPlatform = RequestPlatform(platform);
            if (targetPlatform == PlatformKind.None || targetPlatform == PlatformKind.Neo)
            {
                callback(null, "Unsupported platform: " + platform);
                return;
            }

            var state = AccountManager.Instance.CurrentState;
            if (state == null)
            {
                callback(null, "not logged in");
                return;
            }

            var account = AccountManager.Instance.CurrentAccount;

            RunOnUi(() =>
            {
                var description = $"{transaction.Hash}\n{transaction.Expiration}\n{Encoding.UTF8.GetString(transaction.Payload)}\n{Encoding.UTF8.GetString(transaction.Script)}";

                async Task AskForSignatureAsync()
                {
                    var consent = await PromptAsync($"The dapp wants to sign the following transaction with your {platform} keys. Accept?\n{description}");
                    WindowActivator.Instance.Restore();

                    if (!consent)
                    {
                        callback(null, "user rejected");
                        return;
                    }

                    PhantasmaPhoenix.Cryptography.Signature signature;
                    var msg = transaction.ToByteArray(false);
                    var wif = account.GetWif(AccountManager.Instance.CurrentPasswordHash);

                    switch (kind)
                    {
                        case SignatureKind.Ed25519:
                            var phantasmaKeys = PhantasmaKeys.FromWIF(wif);
                            signature = phantasmaKeys.Sign(msg);
                            break;

                        case SignatureKind.ECDSA:
                            var ethKeys = PhantasmaPhoenix.InteropChains.Legacy.Ethereum.EthereumKey.FromWIF(wif);
                            var signatureBytes = ECDsa.Sign(msg, ethKeys.PrivateKey, ECDsaCurve.Secp256k1);
                            signature = new ECDsaSignature(signatureBytes, ECDsaCurve.Secp256k1);
                            break;

                        default:
                            callback(null, kind + " signatures unsupported");
                            return;
                    }

                    callback(signature, "");
                }

                AskForSignatureAsync().Forget(ex => Log.WriteWarning(ex.ToString()));

            });
        }

        protected override void SignTransaction(string platform, SignatureKind kind, string chain, byte[] script, byte[] payload, int id, ProofOfWork pow, Action<Hash, string> callback)
        {
            var accountManager = AccountManager.Instance;

            if (accountManager.Settings.devMode)
            {
                Log.Write($"WalletConnector: SignTransaction(): Script description: Platform: {platform}\n" +
                    $"SignatureKind: {kind}\n" +
                    $"Chain: {chain}\n" +
                    $"Script: {Base16.Encode(script)}\n" +
                    $"Payload: '{(payload == null ? "" : Encoding.UTF8.GetString(payload))}'\n" +
                    $"ProofOfWork: {pow}");
            }

            var targetPlatform = RequestPlatform(platform);
            if (targetPlatform == PlatformKind.None)
            {
                callback(Hash.Null, "Unsupported platform: " + platform);
                return;
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                callback(Hash.Null, "not logged in");
                return;
            }

            // A payload the transaction cannot carry is refused here, before the user is asked
            // anything. The wallet cannot shorten it, because the sender signs the payload.
            var oversizedPayload = WalletFeeDryRun.DescribeOversizedPayload(payload);
            if (oversizedPayload != null)
            {
                callback(Hash.Null, oversizedPayload);
                return;
            }

            var nexus = accountManager.Settings.nexusName;
            var account = accountManager.CurrentAccount;

            RunOnUi(() =>
            {
                async Task HandleDescriptionAsync()
                {
                    try
                    {
                        var (description, error) = await DescriptionUtils.GetDescriptionAsync(script, accountManager.Settings.devMode, CancellationToken.None);

                        if (description == null)
                        {
                            Log.Write("Error during description parsing.\nDetails: " + error);
                        }
                        else
                        {
                            Log.Write("Script description: " + description);
                        }

                        var consent = await PromptAsync("Allow dapp to send a transaction on your behalf?\n" + description);
                        if (consent)
                        {
                            // The dapp built this script, so its AllowGas call already sets the gas
                            // ceiling, and the wallet must not change it. The estimate only fills
                            // in the number on the confirmation. When no estimate can be made, the
                            // transaction can still be sent, and the confirmation says so.
                            var fee = await QuoteDappScriptAsync(accountManager, chain, script, payload);
                            var draft = WalletTransactionDraft.ForSingleScript(description, script, chain, fee, pow, payload);
                            var (hash, _, sendError) = await SendDraftAsync(draft);
                            WindowActivator.Instance.Restore();
                            callback(hash, sendError);
                        }
                        else
                        {
                            WindowActivator.Instance.Restore();
                            callback(Hash.Null, "user rejected");
                        }
                    }
                    catch (Exception e)
                    {
                        PushMessage("WalletLink", $"Error during description parsing.\nContact the developers.\nDetails: {e.Message}", MessageKind.Error);
                        callback(Hash.Null, "description parsing error");
                    }
                }

                HandleDescriptionAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        /// <summary>
        /// Returns the fee quote of a script a dapp sent. It is the ceiling of the script's own
        /// AllowGas call, sharpened by the node's dry-run where that is available.
        /// Returns null when no honest number can be produced. The prompt then says the fee is
        /// unknown instead of inventing one, and it never stops the dapp. A failure to price
        /// something limits what can be shown. It is not an error in signing.
        /// </summary>
        private static async Task<WalletFeeEstimate> QuoteDappScriptAsync(AccountManager accountManager, string chain, byte[] script, byte[] payload)
        {
            try
            {
                var signer = Address.Parse(accountManager.CurrentState.address);
                return await accountManager.DappFeeEstimator.EstimateDappScriptAsync(
                    accountManager.Settings.nexusName, chain, script, payload, signer.GetPublicKey());
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"Dapp script fee quote unavailable: {ex.Message}");
                return null;
            }
        }

        /// <summary>See <see cref="QuoteDappScriptAsync"/>; ceilings stay exactly as the dapp built them.</summary>
        private static async Task<WalletFeeEstimate> QuoteDappCarbonAsync(AccountManager accountManager, TxMsg txMsg)
        {
            try
            {
                return await accountManager.DappFeeEstimator.EstimateDappCarbonAsync(txMsg);
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"Dapp transaction fee quote unavailable: {ex.Message}");
                return null;
            }
        }

        protected override void SignCarbonTransactionAndBroadcast(byte[] txBytes, Action<Hash, string> callback)
        {
            SignCarbonTransactionAndBroadcast(txBytes, null, callback);
        }

        // Describes a dApp's Carbon transaction, asks the user and sends it through the wallet's send
        // flow. The header names the dApp for a v5 request; the legacy protocol passes none.
        private void SignCarbonTransactionAndBroadcast(byte[] txBytes, string header, Action<Hash, string> callback)
        {
            var accountManager = AccountManager.Instance;

            var state = accountManager.CurrentState;
            if (state == null)
            {
                callback(Hash.Null, "not logged in");
                return;
            }

            var nexus = accountManager.Settings.nexusName;
            var account = accountManager.CurrentAccount;

            RunOnUi(() =>
            {
                async Task HandleDescriptionAsync()
                {
                    try
                    {
                        var txMsg = CarbonBlob.New<TxMsg>(txBytes);
                        var (description, error) = await DescriptionUtils.GetCarbonDescriptionAsync(txMsg, accountManager.Settings.devMode, CancellationToken.None);

                        if (description == null)
                        {
                            Log.Write("Error during description parsing.\nDetails: " + error);
                        }
                        else
                        {
                            Log.Write("Script description: " + description);
                        }

                        var consent = await PromptAsync(WithHeader(header, $"Allow dapp to send a transaction on your behalf?\n\nCurrent nexus: {nexus}, chain: main\n\n{description}"));
                        if (consent)
                        {
                            var fee = await QuoteDappCarbonAsync(accountManager, txMsg);
                            var draft = WalletTransactionDraft.ForCarbon(WithHeader(header, description), txMsg, DomainSettings.RootChainName, fee);
                            var (hash, txResult, sendError) = await SendDraftAsync(draft);
                            WindowActivator.Instance.Restore();

                            // The send flow reports a cancel in one of its dialogs with no hash and no
                            // error: the user decided against the transaction (4001, spec §10).
                            var cancelled = hash == Hash.Null && string.IsNullOrEmpty(sendError);
                            callback(hash, cancelled ? "user rejected" : sendError);
                            ShowTxResult(hash, txResult, sendError, $"The transaction has successfully completed, but it may take up to 30 seconds until the change is reflected in your wallet balance\n");
                        }
                        else
                        {
                            WindowActivator.Instance.Restore();
                            callback(Hash.Null, "user rejected");
                        }
                    }
                    catch (Exception e)
                    {
                        PushMessage("WalletLink", $"Error during description parsing.\nContact the developers.\nDetails: {e.Message}", MessageKind.Error);
                        callback(Hash.Null, "description parsing error");
                    }
                }

                HandleDescriptionAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        protected override void SignData(string platform, SignatureKind kind, byte[] data, int id, Action<string, string, string> callback)
        {
            var accountManager = AccountManager.Instance;

            var targetPlatform = RequestPlatform(platform);
            if (targetPlatform == PlatformKind.None)
            {
                callback(null, null, "Unsupported platform: " + platform);
                return;
            }

            var state = AccountManager.Instance.CurrentState;
            if (state == null)
            {
                callback(null, null, "not logged in");
                return;
            }

            var account = AccountManager.Instance.CurrentAccount;

            RunOnUi(() =>
            {
                var description = System.Text.Encoding.UTF8.GetString(data);

                async Task AskForDataSignatureAsync()
                {
                    var consent = await PromptAsync($"The dapp wants to sign the following data with your {platform} keys. Accept?\n{description}");
                    WindowActivator.Instance.Restore();

                    if (!consent)
                    {
                        callback(null, null, "user rejected");
                        return;
                    }

                    var randomValue = UnityEngine.Random.Range(0, int.MaxValue);
                    var randomBytes = BitConverter.GetBytes(randomValue);

                    var msg = ByteArrayUtils.ConcatBytes(randomBytes, data);

                    PhantasmaPhoenix.Cryptography.Signature signature;

                    var wif = account.GetWif(AccountManager.Instance.CurrentPasswordHash);
                    var phantasmaKeys = PhantasmaKeys.FromWIF(wif);

                    switch (kind)
                    {
                        case SignatureKind.Ed25519:
                            signature = phantasmaKeys.Sign(msg);
                            break;

                        case SignatureKind.ECDSA:

                            if (targetPlatform == PlatformKind.Ethereum || targetPlatform == PlatformKind.BSC)
                            {
                                var ethKeys = PhantasmaPhoenix.InteropChains.Legacy.Ethereum.EthereumKey.FromWIF(wif);

                                var signatureBytes = ECDsa.Sign(msg, ethKeys.PrivateKey, ECDsaCurve.Secp256k1);
                                signature = new ECDsaSignature(signatureBytes, ECDsaCurve.Secp256k1);
                            }
                            else
                            {
                                var neoKeys = PhantasmaPhoenix.InteropChains.Legacy.Neo2.NeoKeys.FromWIF(wif);
                                var signatureBytes = ECDsa.Sign(msg, neoKeys.PrivateKey, ECDsaCurve.Secp256k1);
                                signature = new ECDsaSignature(signatureBytes, ECDsaCurve.Secp256k1);
                            }
                            break;

                        default:
                            callback(null, null, kind + " signatures unsupported");
                            return;
                    }

                    byte[] sigBytes = null;

                    using (var stream = new MemoryStream())
                    {
                        using (var writer = new BinaryWriter(stream))
                        {
                            writer.WriteSignature(signature);
                        }

                        sigBytes = stream.ToArray();
                    }

                    var hexSig = Base16.Encode(sigBytes);
                    var hexRand = Base16.Encode(randomBytes);

                    callback(hexSig, hexRand, null);
                }

                AskForDataSignatureAsync().Forget(ex => Log.WriteWarning(ex.ToString()));

            });
        }

        protected override void Authorize(string dapp, string token, int version, Action<bool, string> callback)
        {
            // Legacy connect: once the user consents, record the token in the per-account dappTokens
            // map (the legacy revocation ledger); the base HandleAuthorize then mirrors it into
            // _connections. v5 connect shares ONLY the consent prompt below - it never writes
            // dappTokens, because a v5 dapp lives in the v5 session store and a stray dappTokens
            // entry would be one that legacy Revoke cannot resolve (the original logout crash).
            RequestDappConsent(dapp, version, (granted, error) =>
            {
                if (granted)
                {
                    AccountManager.Instance.CurrentState?.RegisterDappToken(dapp, token);
                }
                callback(granted, error);
            });
        }

        /// <summary>
        /// Returns the reason the wallet cannot answer a dApp's connect now, or null. A dApp connects
        /// to the Phantasma account, so the current platform becomes Phantasma on the way. The legacy
        /// and the v5 connect share this check; each has its own prompt.
        /// </summary>
        private static string PrepareDappConsent(int version)
        {
            var accountManager = AccountManager.Instance;
            if (version > LinkProtocol)
            {
                return "unknown Phantasma Link version " + version;
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                accountManager.CurrentPlatform = PlatformKind.Phantasma;
            }

            return accountManager.CurrentState == null ? "not logged in" : null;
        }

        // The legacy dApp consent prompt ("give dApp X access to account Y?"). It knows nothing about
        // session tokens or the legacy dappTokens ledger: the caller decides what to persist on a
        // grant.
        private void RequestDappConsent(string dapp, int version, Action<bool, string> callback)
        {
            var notReady = PrepareDappConsent(version);
            if (notReady != null)
            {
                callback(false, notReady);
                return;
            }

            var state = AccountManager.Instance.CurrentState;

            RunOnUi(() =>
            {
                async Task AskAuthorizationAsync()
                {
                    bool result;
                    try
                    {
                        result = await PromptAsync($"Give access to dApp \"{dapp}\" to your \"{state.name}\" account?");
                        WindowActivator.Instance.Restore();
                    }
                    catch (Exception e)
                    {
                        // The caller waits for this callback. A prompt that failed answers it as a
                        // refusal with the reason, so no request stays open.
                        callback(false, e.Message);
                        return;
                    }
                    callback(result, result ? null : "rejected");
                }

                AskAuthorizationAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        #region IWalletLinkV5Ops
        // The clean v5 surface. Each method reuses the SAME internal consent/account/sign/broadcast
        // logic the legacy dispatcher uses (the legacy protected methods above), and translates the
        // legacy-shaped (value, errorString) results into the structured v5 contract. The legacy
        // error strings are this wallet's own internal detail and are mapped here, so nothing
        // legacy ever reaches the v5 protocol (WalletLinkV5). Explicit interface implementation so
        // the v5 surface never collides with the base protected methods of the same name.

        WalletStatus IWalletLinkV5Ops.Status => Status;

        // The address of the open account, or null when none is open. The connect result carries
        // the same address, so the dispatcher can compare it with the account of a session. It
        // makes that comparison before it calls an operation (spec §7, error 5006). The operations
        // below therefore sign with the open account, and that account is the session's account.
        string IWalletLinkV5Ops.SelectedAddress => AccountManager.Instance.MainState?.address;

        void IWalletLinkV5Ops.Connect(LinkCaller caller, Action<LinkConnectResult> done)
        {
            done = AnswerOnce(done, prompts: true);
            PromptInTurn(() =>
            {
                try
                {
                    Connect(caller, done);
                }
                catch (Exception e)
                {
                    done(LinkConnectResult.Fail(LinkFailure.Internal, e.Message));
                }
            });
        }

        private void Connect(LinkCaller caller, Action<LinkConnectResult> done)
        {
            // The v5 session id is owned by the dispatcher, so this path writes NO legacy dappTokens.
            var notReady = PrepareDappConsent(LinkProtocol);
            if (notReady != null)
            {
                done(LinkConnectResult.Fail(MapWalletFailure(notReady), notReady));
                return;
            }

            var state = AccountManager.Instance.CurrentState;
            var header = LinkSessionText.Caller(caller, state.name, state.address);

            RunOnUi(() =>
            {
                async Task AskAsync()
                {
                    try
                    {
                        // The user picks how long the connection keeps (spec §7); the dispatcher
                        // stores the choice with the session.
                        var choice = await ChooseAsync(
                            WithHeader(header, $"Give this dApp access to your account \"{state.name}\"? It will see the address and the balances. Every transaction still needs your confirmation."),
                            "Keep the connection",
                            LinkSessionText.LifetimeLabels,
                            LinkSessionText.DefaultLifetimeIndex,
                            "Allow",
                            "Deny");
                        WindowActivator.Instance.Restore();
                        if (choice < 0)
                        {
                            done(LinkConnectResult.Fail(LinkFailure.UserRejected, "user rejected"));
                            return;
                        }

                        var lifetime = LinkSessionText.LifetimeChoices[choice];
                        GetAccount("phantasma", LinkProtocol, (account, accountError) =>
                        {
                            if (accountError != null)
                            {
                                done(LinkConnectResult.Fail(MapWalletFailure(accountError), accountError));
                                return;
                            }

                            GetWalletVersion(version =>
                                done(LinkConnectResult.Ok(ToLinkAccount(account), Name, version, Nexus, lifetime)));
                        });
                    }
                    catch (Exception e)
                    {
                        done(LinkConnectResult.Fail(LinkFailure.Internal, e.Message));
                    }
                }

                AskAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        void IWalletLinkV5Ops.GetAccount(Action<LinkAccountResult> done)
        {
            done = AnswerOnce(done);
            try
            {
                GetAccount("phantasma", LinkProtocol, (account, error) =>
                {
                    if (error != null)
                    {
                        done(LinkAccountResult.Fail(MapWalletFailure(error), error));
                        return;
                    }
                    done(LinkAccountResult.Ok(ToLinkAccount(account)));
                });
            }
            catch (Exception e)
            {
                done(LinkAccountResult.Fail(LinkFailure.Internal, e.Message));
            }
        }

        void IWalletLinkV5Ops.GetChains(Action<LinkChains> done)
        {
            done = AnswerOnce(done);
            GetNexus(nexus => done(new LinkChains { Nexus = nexus }));
        }

        void IWalletLinkV5Ops.GetWalletInfo(Action<LinkWalletInfo> done)
        {
            done = AnswerOnce(done);
            GetWalletVersion(version =>
                GetPeer(rpc => done(new LinkWalletInfo { Name = Name, Version = version, Rpc = rpc })));
        }

        void IWalletLinkV5Ops.SendTransaction(LinkCaller caller, byte[] serializedTx, LinkTxFormat format, SignatureKind kind, Action<LinkSendResult> done)
        {
            done = AnswerOnce(done, prompts: true);
            PromptInTurn(() =>
            {
                try
                {
                    SendTransaction(caller, serializedTx, format, kind, done);
                }
                catch (Exception e)
                {
                    done(LinkSendResult.Fail(LinkFailure.Internal, e.Message));
                }
            });
        }

        private void SendTransaction(LinkCaller caller, byte[] serializedTx, LinkTxFormat format, SignatureKind kind, Action<LinkSendResult> done)
        {
            var header = CallerHeader(caller);
            switch (format)
            {
                case LinkTxFormat.Carbon:
                    var sendRefusal = DescribeUnusableDappCarbon(serializedTx);
                    if (sendRefusal != null)
                    {
                        done(LinkSendResult.Fail(LinkFailure.InvalidTransaction, sendRefusal));
                        break;
                    }
                    // Reuse the existing Carbon broadcast path verbatim (no duplicated logic).
                    SignCarbonTransactionAndBroadcast(serializedTx, header, (hash, error) =>
                    {
                        if (hash == Hash.Null)
                        {
                            done(LinkSendResult.Fail(MapWalletFailure(error), error));
                            return;
                        }
                        done(LinkSendResult.Ok(hash));
                    });
                    break;

                case LinkTxFormat.Script:
                    SignPrebuiltScriptTransaction(serializedTx, kind, broadcast: true, header, (signedTx, hash, error) =>
                    {
                        if (hash == Hash.Null)
                        {
                            done(LinkSendResult.Fail(MapWalletFailure(error), error));
                            return;
                        }
                        done(LinkSendResult.Ok(hash));
                    });
                    break;

                default:
                    done(LinkSendResult.Fail(LinkFailure.InvalidTransaction, $"Transaction format '{format}' is not supported by this wallet"));
                    break;
            }
        }

        void IWalletLinkV5Ops.SignTransaction(LinkCaller caller, byte[] serializedTx, LinkTxFormat format, SignatureKind kind, Action<LinkSignTransactionResult> done)
        {
            done = AnswerOnce(done, prompts: true);
            PromptInTurn(() =>
            {
                try
                {
                    SignTransaction(caller, serializedTx, format, kind, done);
                }
                catch (Exception e)
                {
                    done(LinkSignTransactionResult.Fail(LinkFailure.Internal, e.Message));
                }
            });
        }

        private void SignTransaction(LinkCaller caller, byte[] serializedTx, LinkTxFormat format, SignatureKind kind, Action<LinkSignTransactionResult> done)
        {
            var header = CallerHeader(caller);
            switch (format)
            {
                case LinkTxFormat.Carbon:
                    // Carbon witnesses are Ed25519-only in the current chain; refuse other kinds
                    // with the structured failure instead of silently signing with the wrong key.
                    if (kind != SignatureKind.Ed25519)
                    {
                        done(LinkSignTransactionResult.Fail(LinkFailure.UnsupportedSignatureKind, "signature kind unsupported"));
                        return;
                    }
                    var signRefusal = DescribeUnusableDappCarbon(serializedTx);
                    if (signRefusal != null)
                    {
                        done(LinkSignTransactionResult.Fail(LinkFailure.InvalidTransaction, signRefusal));
                        return;
                    }
                    SignCarbonTransactionOnly(serializedTx, header, (signedTx, error) =>
                    {
                        if (signedTx == null)
                        {
                            done(LinkSignTransactionResult.Fail(MapWalletFailure(error), error));
                            return;
                        }
                        done(LinkSignTransactionResult.Ok(signedTx));
                    });
                    break;

                case LinkTxFormat.Script:
                    SignPrebuiltScriptTransaction(serializedTx, kind, broadcast: false, header, (signedTx, _, error) =>
                    {
                        if (signedTx == null)
                        {
                            done(LinkSignTransactionResult.Fail(MapWalletFailure(error), error));
                            return;
                        }
                        done(LinkSignTransactionResult.Ok(signedTx));
                    });
                    break;

                default:
                    done(LinkSignTransactionResult.Fail(LinkFailure.InvalidTransaction, $"Transaction format '{format}' is not supported by this wallet"));
                    break;
            }
        }

        void IWalletLinkV5Ops.SignMessage(LinkCaller caller, byte[] message, string display, Action<LinkSignMessageResult> done)
        {
            done = AnswerOnce(done, prompts: true);
            PromptInTurn(() =>
            {
                try
                {
                    SignMessage(caller, message, display, done);
                }
                catch (Exception e)
                {
                    done(LinkSignMessageResult.Fail(LinkFailure.Internal, e.Message));
                }
            });
        }

        private void SignMessage(LinkCaller caller, byte[] message, string display, Action<LinkSignMessageResult> done)
        {
            var accountManager = AccountManager.Instance;
            var state = accountManager.CurrentState;
            if (state == null)
            {
                done(LinkSignMessageResult.Fail(LinkFailure.NotLoggedIn, "not logged in"));
                return;
            }
            var account = accountManager.CurrentAccount;

            RunOnUi(() =>
            {
                async Task AskSignMessageAsync()
                {
                    try
                    {
                        // Spec §8 display rule: show the message as UTF-8 when it decodes cleanly,
                        // otherwise a digest + byte length; the dApp's display hint comes first.
                        var preview = DescribeMessageForConsent(message);
                        var shown = string.IsNullOrEmpty(display) ? preview : display + "\n\n" + preview;
                        var consent = await PromptAsync(WithHeader(CallerHeader(caller), $"The dApp asks you to sign a message. This is NOT a transaction and cannot move funds.\n\n{shown}"));
                        WindowActivator.Instance.Restore();

                        if (!consent)
                        {
                            done(LinkSignMessageResult.Fail(LinkFailure.UserRejected, "user rejected"));
                            return;
                        }

                        // §8 construction: DOMAIN_TAG || random(32, CSPRNG) || message - the domain
                        // tag makes the signature non-replayable as a transaction, the random comes
                        // from a cryptographic RNG (the legacy SignData used 4 weak UnityRandom
                        // bytes, which must never be reused). The signature is a RAW 64-byte
                        // Ed25519 detached signature so any NaCl stack can verify it against the
                        // account public key.
                        var random = LinkSignMessage.GenerateRandom();
                        var payload = LinkSignMessage.BuildPayload(message, random);
                        var wif = account.GetWif(accountManager.CurrentPasswordHash);
                        var keys = PhantasmaKeys.FromWIF(wif);
                        var signature = Ed25519.Sign(payload, keys.PrivateKey);
                        done(LinkSignMessageResult.Ok(signature, random));
                    }
                    catch (Exception e)
                    {
                        // The dApp waits for an answer; a failure in the prompt or the signing is it.
                        done(LinkSignMessageResult.Fail(LinkFailure.Internal, e.Message));
                    }
                }

                AskSignMessageAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        /// <summary>Human preview of a to-be-signed message: clean UTF-8 verbatim, anything
        /// binary as a digest + length (the user must never confirm invisible content).</summary>
        private static string DescribeMessageForConsent(byte[] message)
        {
            var text = Encoding.UTF8.GetString(message);
            var looksReadable = !text.Contains('\uFFFD') &&
                text.All(ch => !char.IsControl(ch) || ch == '\n' || ch == '\r' || ch == '\t');
            if (looksReadable && text.Length > 0)
            {
                return text;
            }
            return $"(binary message, {message.Length} bytes, SHA-256 {Base16.Encode(message.Sha256())})";
        }

        /// <summary>Carbon sign-only: parse, describe, ask consent, sign - but never broadcast
        /// (the dApp submits the returned SignedTxMsg itself).</summary>
        private void SignCarbonTransactionOnly(byte[] txBytes, string header, Action<byte[], string> callback)
        {
            var accountManager = AccountManager.Instance;
            var state = accountManager.CurrentState;
            if (state == null)
            {
                callback(null, "not logged in");
                return;
            }
            var nexus = accountManager.Settings.nexusName;
            var account = accountManager.CurrentAccount;

            RunOnUi(() =>
            {
                async Task HandleAsync()
                {
                    try
                    {
                        var txMsg = CarbonBlob.New<TxMsg>(txBytes);
                        var (description, error) = await DescriptionUtils.GetCarbonDescriptionAsync(txMsg, accountManager.Settings.devMode, CancellationToken.None);
                        if (description == null)
                        {
                            Log.Write("Error during description parsing.\nDetails: " + error);
                        }

                        var consent = await PromptAsync(WithHeader(header, $"Allow dapp to SIGN a transaction WITHOUT sending it? The dapp will submit it itself.\n\nCurrent nexus: {nexus}, chain: main\n\n{description}"));
                        WindowActivator.Instance.Restore();
                        if (!consent)
                        {
                            callback(null, "user rejected");
                            return;
                        }

                        var wif = account.GetWif(accountManager.CurrentPasswordHash);
                        var keys = PhantasmaKeys.FromWIF(wif);

                        byte[] signed;
                        try
                        {
                            signed = TxMsgSigner.Sign(txMsg, keys);
                        }
                        catch (Exception signError)
                        {
                            // The signer refuses a message the chain would refuse too. A message
                            // that offers no gas is one case. A message whose signatures these
                            // keys cannot produce is the other. The transaction belongs to the
                            // dapp, so the dapp gets the reason, and the user sees no error
                            // blaming the wallet.
                            Log.WriteWarning($"Refused to sign a dapp transaction: {signError.Message}");
                            callback(null, signError.Message);
                            return;
                        }

                        callback(signed, "");
                    }
                    catch (Exception e)
                    {
                        PushMessage("WalletLink", $"Error during description parsing.\nContact the developers.\nDetails: {e.Message}", MessageKind.Error);
                        callback(null, "description parsing error");
                    }
                }

                HandleAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        /// <summary>
        /// Returns the reason a prebuilt transaction can be neither signed nor sent, or null when
        /// there is none. It reads the transaction alone and nothing about the wallet's state.
        /// </summary>
        /// <remarks>
        /// The wallet only works on its OWN nexus. A transaction built for another one is refused
        /// outright, and never re-wrapped onto this nexus.
        /// A payload the transaction cannot carry is refused as well, and before the user is asked
        /// anything. The wallet cannot shorten it, because the sender signs the payload. This path
        /// also signs without sending, and a signature over a payload no node will accept is worth
        /// no more than a transaction that is refused.
        /// </remarks>
        internal static string DescribeUnusablePrebuiltTransaction(PhantasmaPhoenix.Protocol.Transaction tx, string walletNexus)
        {
            if (!string.Equals(tx.NexusName, walletNexus, StringComparison.Ordinal))
            {
                return $"nexus mismatch: transaction nexus '{tx.NexusName}' does not match wallet nexus '{walletNexus}'";
            }

            return WalletFeeDryRun.DescribeOversizedPayload(tx.Payload);
        }

        /// <summary>
        /// Returns the reason a Carbon transaction a dApp built cannot be signed as it is, or null
        /// when there is none. The wallet signs a dApp's transaction without changing it (spec
        /// §9.5). The send path stamps an expiry of zero and plans the gas of an offer of zero, so a
        /// message that lacks either is refused before the user is asked.
        /// </summary>
        internal static string DescribeUnusableDappCarbonTransaction(TxMsg txMsg)
        {
            if (txMsg.expiry == 0)
            {
                return "the transaction has no expiry";
            }

            if (txMsg.maxGas == 0)
            {
                return "the transaction offers no gas";
            }

            return null;
        }

        /// <summary>Reads the message and applies <see cref="DescribeUnusableDappCarbonTransaction"/>.
        /// A message that does not parse is left to the signing path, which reports it.</summary>
        private static string DescribeUnusableDappCarbon(byte[] txBytes)
        {
            try
            {
                return DescribeUnusableDappCarbonTransaction(CarbonBlob.New<TxMsg>(txBytes));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Shared v5 path for PREBUILT classic (script-format) transactions: parse, describe the
        /// embedded script, ask consent, sign the dApp's bytes as they are with the REQUESTED key
        /// kind (spec §9.5, §9.7), then either return the signed bytes or send them through the
        /// wallet's send flow, which asks for the password and shows the result. Proof-of-work on a
        /// prebuilt transaction is the builder's job (spec §9.5).
        /// </summary>
        private void SignPrebuiltScriptTransaction(byte[] serializedTx, SignatureKind kind, bool broadcast, string header, Action<byte[], Hash, string> callback)
        {
            var accountManager = AccountManager.Instance;
            var state = accountManager.CurrentState;
            if (state == null)
            {
                callback(null, Hash.Null, "not logged in");
                return;
            }

            var tx = PhantasmaPhoenix.Protocol.Transaction.Unserialize(serializedTx);
            if (tx == null)
            {
                callback(null, Hash.Null, "invalid transaction");
                return;
            }

            var nexus = accountManager.Settings.nexusName;
            var unusable = DescribeUnusablePrebuiltTransaction(tx, nexus);
            if (unusable != null)
            {
                callback(null, Hash.Null, unusable);
                return;
            }

            if (kind != SignatureKind.Ed25519 && kind != SignatureKind.ECDSA)
            {
                callback(null, Hash.Null, "signature kind unsupported");
                return;
            }

            var account = accountManager.CurrentAccount;

            RunOnUi(() =>
            {
                async Task HandleAsync()
                {
                    try
                    {
                        var (description, error) = await DescriptionUtils.GetDescriptionAsync(tx.Script, accountManager.Settings.devMode, CancellationToken.None);
                        if (description == null)
                        {
                            Log.Write("Error during description parsing.\nDetails: " + error);
                        }

                        var action = broadcast ? "send a transaction on your behalf" : "SIGN a transaction WITHOUT sending it (the dapp will submit it itself)";
                        var consent = await PromptAsync(WithHeader(header, $"Allow dapp to {action}?\n\nTransaction nexus: {tx.NexusName}, chain: {tx.ChainName} (wallet nexus: {nexus})\n\n{description}"));
                        if (!consent)
                        {
                            WindowActivator.Instance.Restore();
                            callback(null, Hash.Null, "user rejected");
                            return;
                        }

                        // A send goes through the wallet's send flow: the fee, the warning of the
                        // dry run, the password prompt, the progress and the on-chain confirmation,
                        // like a transaction the wallet built. The draft carries the dApp's
                        // transaction, so the flow signs it as it is and the dApp's hash holds.
                        if (broadcast)
                        {
                            var sendUi = Ui;
                            if (sendUi == null)
                            {
                                WindowActivator.Instance.Restore();
                                callback(null, Hash.Null, "UI bridge is unavailable.");
                                return;
                            }

                            var fee = await QuoteDappScriptAsync(accountManager, tx.ChainName, tx.Script, tx.Payload);
                            var draft = WalletTransactionDraft.ForPrebuiltTransaction(WithHeader(header, description), tx, fee, kind);
                            var (routedHash, _, routedError) = await sendUi.SendTransactionDraftAsync(draft);
                            WindowActivator.Instance.Restore();
                            if (routedHash == Hash.Null && string.IsNullOrEmpty(routedError))
                            {
                                // The send flow reports a cancel in one of its dialogs with no hash
                                // and no error: the user decided against the transaction.
                                routedError = "user rejected";
                            }
                            callback(null, routedHash, routedError);
                            return;
                        }

                        // Sign only: the dApp sends the bytes itself.
                        WindowActivator.Instance.Restore();
                        var wif = account.GetWif(accountManager.CurrentPasswordHash);
                        callback(AccountManager.SignPrebuiltTransaction(tx, wif, kind), Hash.Null, "");
                    }
                    catch (Exception e)
                    {
                        PushMessage("WalletLink", $"Error during transaction handling.\nContact the developers.\nDetails: {e.Message}", MessageKind.Error);
                        callback(null, Hash.Null, "description parsing error");
                    }
                }

                HandleAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        void IWalletLinkV5Ops.ConfirmPairing(LinkPairingParams pairing, Action<LinkPairingDecision> done)
        {
            done = AnswerOnce(done, prompts: true);
            PromptInTurn(() =>
            {
                try
                {
                    ConfirmPairing(pairing, done);
                }
                catch (Exception e)
                {
                    // Declined, as a pairing whose prompt fails: the endpoint drops it.
                    Log.WriteWarning($"Pairing prompt failed: {e.Message}");
                    done(LinkPairingDecision.Decline());
                }
            });
        }

        private void ConfirmPairing(LinkPairingParams pairing, Action<LinkPairingDecision> done)
        {
            RunOnUi(() =>
            {
                async Task AskPairingAsync()
                {
                    try
                    {
                        // This approval is the ONLY consent on the one-tap path: right after it the
                        // deeplink endpoint pushes the connect result to the dApp (spec §15 step 3),
                        // so the text must state the full grant - account visibility + requests.
                        // Transactions still get their own confirmation, and the endpoint only
                        // pushes a session when the pairing meta carries a dApp name. The user picks
                        // how long the connection keeps (spec §7).
                        var state = AccountManager.Instance.MainState;
                        var header = LinkSessionText.Pairing(pairing, state?.name, state?.address);
                        var choice = await ChooseAsync(
                            WithHeader(header, "Pair with this dApp? It will see your account (address and balances) and can send requests to this wallet. Every transaction still needs your confirmation."),
                            "Keep the connection",
                            LinkSessionText.LifetimeLabels,
                            LinkSessionText.DefaultLifetimeIndex,
                            "Pair",
                            "Decline");
                        WindowActivator.Instance.Restore();
                        done(choice < 0
                            ? LinkPairingDecision.Decline()
                            : LinkPairingDecision.Approve(LinkSessionText.LifetimeChoices[choice]));
                    }
                    catch (Exception e)
                    {
                        // A pairing the wallet could not ask about is declined, so the endpoint
                        // drops it and the dApp can offer to pair again.
                        Log.WriteWarning($"Pairing prompt failed: {e.Message}");
                        done(LinkPairingDecision.Decline());
                    }
                }

                AskPairingAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
            });
        }

        void IWalletLinkV5Ops.InvokeScript(string chain, byte[] script, Action<LinkInvokeResult> done)
        {
            done = AnswerOnce(done);
            InvokeScript(chain, script, 0, (results, error) =>
            {
                // This callback runs on a thread-pool continuation of the node call; the wrapped
                // done moves the answer to the dispatch thread.
                if (results == null)
                {
                    done(LinkInvokeResult.Fail(MapWalletFailure(error), error));
                    return;
                }
                try
                {
                    // The node answers each VM result in hexadecimal. The contract carries the bytes,
                    // and the dispatcher encodes them for the wire (spec §9.5).
                    done(LinkInvokeResult.Ok(results.Select(result => Base16.Decode(result)).ToArray()));
                }
                catch (Exception e)
                {
                    done(LinkInvokeResult.Fail(LinkFailure.Internal, e.Message));
                }
            });
        }

        // Map this wallet's own internal error strings (from the legacy protected ops) to a
        // structured v5 failure. Confined to the wallet; the v5 protocol never sees these strings.
        private static LinkFailure MapWalletFailure(string error)
        {
            if (string.IsNullOrEmpty(error)) return LinkFailure.Internal;
            if (error == "rejected" || error == "user rejected") return LinkFailure.UserRejected;
            // The send flow reports a password prompt the user cancelled as a failed authorization.
            if (error == "Authorization failed.") return LinkFailure.UserRejected;
            if (error == "not logged in") return LinkFailure.NotLoggedIn;
            if (error == "description parsing error") return LinkFailure.InvalidTransaction;
            if (error == "invalid transaction") return LinkFailure.InvalidTransaction;
            if (error == "signature kind unsupported") return LinkFailure.UnsupportedSignatureKind;
            if (error.StartsWith("nexus mismatch", StringComparison.Ordinal)) return LinkFailure.NexusMismatch;
            return LinkFailure.Internal;
        }

        private static LinkAccount ToLinkAccount(Account account)
        {
            var balances = account.balances ?? Array.Empty<Balance>();
            return new LinkAccount
            {
                Address = account.address ?? "",
                Name = account.name ?? "",
                Avatar = account.avatar ?? "",
                Balances = balances.Select(b => new LinkBalance
                {
                    Symbol = b.symbol ?? "",
                    Value = b.value ?? "",
                    Decimals = (int)b.decimals,
                }).ToArray(),
            };
        }
        #endregion
    }
}
