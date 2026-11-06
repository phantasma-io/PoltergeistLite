using System.Collections.Generic;
using UnityEngine;
using System;
using System.IO;
using System.Linq;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.VM;
using Poltergeist.Wallet;
using PhantasmaPhoenix.Core.Extensions;
using Newtonsoft.Json.Linq;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.NFT;
using PhantasmaPhoenix.NFT.Extensions;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.TxHelpers;
using PhantasmaPhoenix.Unity.Core.Logging;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Numerics;

namespace Poltergeist
{
    public partial class AccountManager
    {
        public void SignAndSendTransaction(string chain, byte[] script, byte[] payload, Action<Hash, string> callback, Func<byte[], byte[], byte[], byte[]> customSignFunction = null)
        {
            async Task ExecuteAsync()
            {
                if (payload == null)
                {
                    payload = System.Text.Encoding.UTF8.GetBytes(WalletIdentifier);
                }

                switch (CurrentPlatform)
                {
                    case PlatformKind.Phantasma:
                        {
                            try
                            {
                                // The SDK stamps the expiry: TxLimits.DefaultExpiryMs from now, the
                                // lifetime a Carbon draft gets in SignAndSendCarbonTransaction below.
                                var result = await AsyncPhantasma.FromApi(
                                    (Action<string, string> onSuccess, Action<EPHANTASMA_SDK_ERROR_TYPE, string> onError) =>
                                        phantasmaApi.SignAndSendTransaction(
                                            PhantasmaKeys.FromWIF(CurrentWif),
                                            Settings.nexusName,
                                            script,
                                            chain,
                                            payload,
                                            onSuccess,
                                            onError,
                                            customSignFunction,
                                            timeout: WebClient.DefaultTimeout,
                                            retries: NetworkRetryPolicy.Retries),
                                    CancellationToken.None);

                                var hashText = result.Item1;
                                var encodedTx = result.Item2;

                                if (Settings.devMode)
                                {
                                    Log.Write($"SignAndSendTransactionWithPayload(): Encoded tx: {encodedTx}");
                                }

                                if (!string.IsNullOrEmpty(hashText))
                                {
                                    try
                                    {
                                        callback(Hash.Parse(hashText), null);
                                    }
                                    catch (Exception e)
                                    {
                                        Log.WriteWarning("Error parsing hash: " + e.Message);
                                        callback(Hash.Null, $"Error: hashText={hashText}");
                                    }
                                }
                                else
                                {
                                    callback(Hash.Null, "Failed to send transaction");
                                }
                            }
                            catch (PhantasmaRequestException ex)
                            {
                                RotateRpcOnWebError(ex);

                                callback(Hash.Null, ex.Message);
                            }
                            catch (Exception ex)
                            {
                                // Building or signing the transaction can fail before any request
                                // goes out. The caller waits for this callback, so it is answered
                                // here as well.
                                Log.WriteWarning($"Sending the script transaction failed: {ex}");
                                callback(Hash.Null, ex.Message);
                            }

                            break;
                        }

                    default:
                        {
                            callback(Hash.Null, "not implemented for " + CurrentPlatform);
                            break;
                        }
                }

            }

            ExecuteAsync().Forget(LogTaskException);
        }

        /// <summary>
        /// Returns the bytes of a transaction a dApp built, with the signature of the key in
        /// <paramref name="wif"/> added (Link v5, spec §9.5 and §9.7). Nothing else changes: the hash
        /// stays the dApp's, and the signatures the dApp added stay in front of the new one.
        /// </summary>
        internal static byte[] SignPrebuiltTransaction(PhantasmaPhoenix.Protocol.Transaction tx, string wif, SignatureKind kind)
        {
            var message = tx.ToByteArray(false);
            Signature signature;
            switch (kind)
            {
                case SignatureKind.Ed25519:
                    signature = PhantasmaKeys.FromWIF(wif).Sign(message);
                    break;

                case SignatureKind.ECDSA:
                    // The secp256k1 key of the account, the one its Ethereum and BSC addresses
                    // derive from. The transaction still goes to Phantasma (spec §9.7).
                    var ethKeys = PhantasmaPhoenix.InteropChains.Legacy.Ethereum.EthereumKey.FromWIF(wif);
                    signature = new ECDsaSignature(ECDsa.Sign(message, ethKeys.PrivateKey, ECDsaCurve.Secp256k1), ECDsaCurve.Secp256k1);
                    break;

                default:
                    throw new ArgumentException($"{kind} signatures are not supported");
            }

            tx.AddSignature(signature);
            return tx.ToByteArray(true);
        }

        /// <summary>
        /// Signs a transaction a dApp built with the selected account and sends it as it is (Link
        /// v5, spec §9.5). The callback gets the dApp's hash, or the reason it was not sent.
        /// </summary>
        public void SendPrebuiltTransaction(PhantasmaPhoenix.Protocol.Transaction tx, SignatureKind kind, Action<Hash, string> callback)
        {
            async Task ExecuteAsync()
            {
                try
                {
                    var signed = SignPrebuiltTransaction(tx, CurrentWif, kind);
                    var (sentHash, _, _) = await AsyncPhantasma.FromApi(
                        (Action<string, string, Hash> onSuccess, Action<EPHANTASMA_SDK_ERROR_TYPE, string> onError) =>
                            phantasmaApi.SendRawTransaction(
                                Base16.Encode(signed),
                                tx.Hash,
                                onSuccess,
                                onError,
                                timeout: WebClient.DefaultTimeout,
                                retries: NetworkRetryPolicy.Retries),
                        CancellationToken.None);

                    if (string.IsNullOrEmpty(sentHash))
                    {
                        callback(Hash.Null, "Failed to send transaction");
                        return;
                    }

                    callback(Hash.Parse(sentHash), null);
                }
                catch (PhantasmaRequestException ex)
                {
                    RotateRpcOnWebError(ex);
                    callback(Hash.Null, ex.Message);
                }
                catch (Exception ex)
                {
                    // Signing can fail before any request goes out. The caller waits for this
                    // callback, so it is answered here as well.
                    Log.WriteWarning($"Sending the dApp's transaction failed: {ex}");
                    callback(Hash.Null, ex.Message);
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        public void SignAndSendCarbonTransaction(TxMsg tx, Action<Hash, string> callback)
        {
            async Task ExecuteAsync()
            {
                switch (CurrentPlatform)
                {
                    case PlatformKind.Phantasma:
                        {
                            try
                            {
                                // A draft the wallet built leaves the expiry at zero, so the time
                                // starts running here, when the transaction is signed. It does not
                                // run while the user reads the confirmation.
                                // The lifetime is the SDK default, TxLimits.DefaultExpiryMs, the one a
                                // script transaction gets from the SDK as well. The wallet signs and
                                // sends in one call, so a longer lifetime would only keep a
                                // transaction admissible after the wallet reported it as failed; a
                                // copy signed again gets another id, and both could execute.
                                // A transaction sent by a dapp carries its own expiry and is signed
                                // exactly as it arrived.
                                if (tx.expiry == 0)
                                {
                                    tx.expiry = TxLimits.DefaultExpiry();
                                }
                                var result = await AsyncPhantasma.FromApi(
                                    (Action<string, string> onSuccess, Action<EPHANTASMA_SDK_ERROR_TYPE, string> onError) =>
                                        phantasmaApi.SignAndSendCarbonTransaction(
                                            PhantasmaKeys.FromWIF(CurrentWif),
                                            tx,
                                            onSuccess,
                                            onError,
                                            timeout: WebClient.DefaultTimeout,
                                            retries: NetworkRetryPolicy.Retries),
                                    CancellationToken.None);

                                var hashText = result.Item1;
                                var encodedTx = result.Item2;

                                if (Settings.devMode)
                                {
                                    Log.Write($"SignAndSendCarbonTransaction(): Encoded tx: {encodedTx}");
                                }

                                if (!string.IsNullOrEmpty(hashText))
                                {
                                    try
                                    {
                                        callback(Hash.Parse(hashText), null);
                                    }
                                    catch (Exception e)
                                    {
                                        Log.WriteWarning("Error parsing hash: " + e.Message);
                                        callback(Hash.Null, $"Error: hashText={hashText}");
                                    }
                                }
                                else
                                {
                                    callback(Hash.Null, "Failed to send transaction");
                                }
                            }
                            catch (PhantasmaRequestException ex)
                            {
                                RotateRpcOnWebError(ex);

                                callback(Hash.Null, ex.Message);
                            }
                            catch (Exception ex)
                            {
                                // Signing can fail before any request goes out, for example when
                                // the gas configuration cannot be read after a change of endpoint.
                                // The caller waits for this callback, so it is answered here as
                                // well.
                                Log.WriteWarning($"Sending the Carbon transaction failed: {ex}");
                                callback(Hash.Null, ex.Message);
                            }

                            break;
                        }

                    default:
                        {
                            callback(Hash.Null, "not implemented for " + CurrentPlatform);
                            break;
                        }
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        public void InvokeScript(string chain, byte[] script, Action<string[], string> callback)
        {
            async Task ExecuteAsync()
            {
                switch (CurrentPlatform)
                {
                    case PlatformKind.Phantasma:
                        {
                            Log.Write("InvokeScript: " + System.Text.Encoding.UTF8.GetString(script), Log.Level.Debug1);
                            try
                            {
                                var result = await AsyncPhantasma.FromApi<PhantasmaPhoenix.RPC.Models.ScriptResult>(
                                    (onSuccess, onError) => phantasmaApi.InvokeRawScript(
                                        chain,
                                        Base16.Encode(script),
                                        onSuccess,
                                        onError,
                                        timeout: WebClient.DefaultTimeout,
                                        retries: NetworkRetryPolicy.Retries),
                                    CancellationToken.None);

                                Log.Write("InvokeScript result: " + result.Result, Log.Level.Debug1);
                                callback(result.Results, null);
                            }
                            catch (PhantasmaRequestException ex)
                            {
                                RotateRpcOnWebError(ex);
                                callback(null, ex.Message);
                            }

                            break;
                        }
                    default:
                        {
                            callback(null, "not implemented for " + CurrentPlatform);
                            break;
                        }
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        public void InvokeScriptPhantasma(string chain, byte[] script, Action<byte[], string> callback)
        {
            async Task ExecuteAsync()
            {
                Log.Write("InvokeScriptPhantasma: " + System.Text.Encoding.UTF8.GetString(script), Log.Level.Debug1);
                try
                {
                    var result = await AsyncPhantasma.FromApi<PhantasmaPhoenix.RPC.Models.ScriptResult>(
                        (onSuccess, onError) => phantasmaApi.InvokeRawScript(
                            chain,
                            Base16.Encode(script),
                            onSuccess,
                            onError,
                            timeout: WebClient.DefaultTimeout,
                            retries: NetworkRetryPolicy.Retries),
                        CancellationToken.None);
                    Log.Write("InvokeScriptPhantasma result: " + result.Result, Log.Level.Debug1);
                    callback(Base16.Decode(result.Result), null);
                }
                catch (PhantasmaRequestException ex)
                {
                    RotateRpcOnWebError(ex);
                    callback(null, ex.Message);
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        public void WriteArchive(Hash hash, int blockIndex, byte[] data, Action<bool, string> callback)
        {
            async Task ExecuteAsync()
            {
                switch (CurrentPlatform)
                {
                    case PlatformKind.Phantasma:
                        {
                            Log.Write("WriteArchive: " + hash, Log.Level.Debug1);
                            try
                            {
                                var result = await AsyncPhantasma.FromApi<bool>(
                                    (onSuccess, onError) => phantasmaApi.WriteArchive(hash.ToString(), blockIndex, data, onSuccess, onError),
                                    CancellationToken.None);
                                Log.Write("WriteArchive result: " + result, Log.Level.Debug1);
                                callback(result, null);
                            }
                            catch (PhantasmaRequestException ex)
                            {
                                RotateRpcOnWebError(ex);
                                callback(false, ex.Message);
                            }
                            break;
                        }
                    default:
                        {
                            callback(false, "not implemented for " + CurrentPlatform);
                            break;
                        }
                }
            }

            ExecuteAsync().Forget(LogTaskException);
        }

        // Tells the wallet that an account has just been loaded and that its balances and history
        // still have to be read.
        public void RequestConfirmation(string transactionHash, int checkCount, Action<TransactionResult, string> callback)
        {
            async Task ExecuteAsync()
            {
                switch (CurrentPlatform)
                {
                    case PlatformKind.Phantasma:
                        try
                        {
                            var txResult = await AsyncPhantasma.FromApi<TransactionResult>(
                                (onSuccess, onError) => phantasmaApi.GetTransaction(
                                    transactionHash,
                                    onSuccess,
                                    onError,
                                    timeout: WebClient.DefaultTimeout,
                                    retries: NetworkRetryPolicy.Retries),
                                CancellationToken.None);

                            if (txResult.State == ExecutionState.Running)
                            {
                                callback(txResult, "pending");
                            }
                            else if (txResult.State == ExecutionState.Break || txResult.State == ExecutionState.Fault)
                            {
                                if (string.IsNullOrEmpty(txResult.DebugComment) && checkCount <= 6)
                                {
                                    // Waits a moment, because more information about the failure
                                    // may still arrive.
                                    callback(txResult, "pending");
                                }
                                else
                                {
                                    callback(txResult, "Transaction failed");
                                }
                            }
                            else
                            {
                                callback(txResult, null);
                            }
                        }
                        catch (PhantasmaRequestException ex)
                        {
                            RotateRpcOnWebError(ex);

                            var msg = ex.Message;
                            if (checkCount <= maxChecks)
                            {
                                if (ex.ErrorType == EPHANTASMA_SDK_ERROR_TYPE.FAILED_PARSING_JSON)
                                {
                                    msg = "Cannot determine if transaction was successful or not due to incorrect RPC response. " + msg;
                                }
                                else if (msg.ToUpperInvariant().Contains("PENDING") || msg.ToUpperInvariant().Contains("TRANSACTION NOT FOUND"))
                                {
                                    // A transaction that is pending or not found is waited for
                                    // until the timeout, so that no later news about it is missed.
                                    msg = "pending";
                                }
                                callback(null, msg);
                            }
                            else
                            {
                                callback(null, "timeout");
                            }
                        }

                        break;

                    default:
                        callback(null, "not implemented: " + CurrentPlatform);
                        break;
                }
            }

            ExecuteAsync().Forget(LogTaskException);

        }

    }
}
