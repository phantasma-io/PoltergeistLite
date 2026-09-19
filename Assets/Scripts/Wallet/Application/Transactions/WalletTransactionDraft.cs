using System;
using System.Collections.Generic;
using System.Numerics;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using Poltergeist;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Immutable description of a prepared transaction (scripts or carbon payload) before sending.
    /// </summary>
    public sealed class WalletTransactionDraft
    {
        private WalletTransactionDraft(string description, string chain, WalletFeeEstimate fee, ProofOfWork pow, byte[] script, IReadOnlyList<byte[]> scripts, TxMsg? carbonTx, byte[] payload, TransferRequest? transferRequest, bool dappSupplied = false)
        {
            Description = description ?? string.Empty;
            Chain = chain ?? string.Empty;
            Fee = fee;
            PoW = pow;
            Script = script;
            Scripts = scripts;
            CarbonTx = carbonTx;
            Payload = payload;
            TransferRequest = transferRequest;
            IsDappSupplied = dappSupplied;
        }

        public string Description { get; }
        public string Chain { get; }

        /// <summary>
        /// The chain-derived fee estimate this transaction was built against.
        /// </summary>
        /// <remarks>
        /// The ceilings are already in place. A Carbon transaction carries them in its TxMsg, and a
        /// script carries them in its AllowGas call. The estimate is kept here so that the send
        /// path can show the expected bill without pricing the transaction again.
        /// </remarks>
        public WalletFeeEstimate Fee { get; }

        /// <summary>True when a dapp built this transaction and the wallet only signs and sends it.</summary>
        /// <remarks>
        /// Such a transaction was already shown to the user by the prompt that allowed the dapp,
        /// and the wallet cannot change what it does. The send path therefore asks the user
        /// nothing more about it.
        /// </remarks>
        public bool IsDappSupplied { get; }

        public ProofOfWork PoW { get; }
        public byte[] Script { get; }
        public IReadOnlyList<byte[]> Scripts { get; }
        public TxMsg? CarbonTx { get; }
        public byte[] Payload { get; }
        public TransferRequest? TransferRequest { get; }

        public bool IsCarbonTransaction => CarbonTx.HasValue;
        public bool HasScripts => Script != null || (Scripts != null && Scripts.Count > 0);

        public static WalletTransactionDraft ForSingleScript(string description, byte[] script, string chain, WalletFeeEstimate fee, ProofOfWork pow, byte[] payload = null, TransferRequest? transferRequest = null, bool dappSupplied = false)
        {
            return new WalletTransactionDraft(description, chain, fee, pow, script, null, null, payload, transferRequest, dappSupplied);
        }

        public static WalletTransactionDraft ForScripts(string description, IReadOnlyList<byte[]> scripts, string chain, WalletFeeEstimate fee, ProofOfWork pow, byte[] payload = null, TransferRequest? transferRequest = null)
        {
            return new WalletTransactionDraft(description, chain, fee, pow, null, scripts, null, payload, transferRequest);
        }

        public static WalletTransactionDraft ForCarbon(string description, TxMsg tx, string chain, WalletFeeEstimate fee, byte[] payload = null, bool dappSupplied = false)
        {
            return new WalletTransactionDraft(description, chain, fee, ProofOfWork.None, null, null, tx, payload, null, dappSupplied);
        }
    }

    public sealed class WalletTransactionDraftResult
    {
        private WalletTransactionDraftResult(bool success, WalletTransactionDraft draft, string error, BigInteger amount)
        {
            Success = success;
            Draft = draft;
            Error = error ?? string.Empty;
            Amount = amount;
        }

        public bool Success { get; }
        public WalletTransactionDraft Draft { get; }
        public string Error { get; }
        public BigInteger Amount { get; }

        public static WalletTransactionDraftResult CreateSuccess(WalletTransactionDraft draft, BigInteger amount = default)
        {
            return new WalletTransactionDraftResult(true, draft, null, amount);
        }

        public static WalletTransactionDraftResult Fail(string error)
        {
            return new WalletTransactionDraftResult(false, null, error, 0);
        }
    }
}
