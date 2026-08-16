using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.VM;
using Poltergeist;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds NFT transaction scripts (burn/transfer) so UI layers stay thin.
    /// </summary>
    public sealed class WalletNftTransactionBuilder
    {
        // The largest number of NFTs one transaction carries. A longer selection is split into
        // several transactions, and each one is priced, signed and sent on its own.
        // Transfers and burns share this number. Both grow with every item, in the size of the
        // script, in work units and in event bytes. A script without a limit would outgrow the fee
        // estimate made for it.
        private const int ChunkSize = 100;

        public byte[] BuildBurnScript(string symbol, IEnumerable<string> nftIds, Address source, BigInteger gasPrice, BigInteger gasLimit)
        {
            var ids = nftIds?.Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string>();
            if (ids.Count == 0)
            {
                throw new ArgumentException("No NFT ids provided.", nameof(nftIds));
            }

            var sb = new ScriptBuilder();
            sb.AllowGas(source, Address.Null, gasPrice, gasLimit);

            foreach (var nftId in ids)
            {
                sb.CallInterop("Runtime.BurnToken", source, symbol, BigInteger.Parse(nftId));
            }

            sb.SpendGas(source);
            return sb.EndScript();
        }

        /// <summary>
        /// Splits an NFT selection into the groups that each become one transaction.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<string>> SplitIds(IEnumerable<string> nftIds)
        {
            var ids = nftIds?.Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string>();
            if (ids.Count == 0)
            {
                throw new ArgumentException("No NFTs provided.", nameof(nftIds));
            }

            return Chunk(ids, ChunkSize).Cast<IReadOnlyList<string>>().ToList();
        }

        public byte[] BuildTransferScript(string symbol, Address source, Address destination, IReadOnlyList<string> nftIds, BigInteger gasPrice, BigInteger gasLimit)
        {
            var sb = new ScriptBuilder();
            sb.AllowGas(source, Address.Null, gasPrice, gasLimit);

            foreach (var nftId in nftIds)
            {
                sb.TransferNFT(symbol, source, destination, BigInteger.Parse(nftId));
            }

            sb.SpendGas(source);
            return sb.EndScript();
        }

        public string BuildTransferDescription(string symbol, Address destination, IEnumerable<string> nftIds)
        {
            var descBuilder = new StringBuilder();
            descBuilder.AppendLine($"Transfer {symbol} NFTs");

            foreach (var nftId in nftIds)
            {
                var nftDescription = string.Empty;
                if (string.Equals(symbol, "TTRS", StringComparison.OrdinalIgnoreCase))
                {
                    var item = TtrsStore.GetNft(nftId);
                    if (!string.IsNullOrEmpty(item.id))
                    {
                        if (!string.IsNullOrEmpty(item.item_info.name_english))
                        {
                            var name = item.item_info.name_english;
                            nftDescription = " " + (name.Length > 25 ? name.Substring(0, 22) + "..." : name);
                        }

                        nftDescription += " Minted " + item.timestamp.ToString("dd.MM.yy") + " #" + item.mint;
                    }
                }

                // AbbreviateMiddle returns a short id unchanged. The two calls to Substring that
                // used to be here threw on any id shorter than 10 characters.
                descBuilder.AppendLine($"#{WalletTextFormatter.AbbreviateMiddle(nftId, 5, 5)}{nftDescription}");
            }

            descBuilder.Append($"to {destination}.");
            return descBuilder.ToString();
        }

        private static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> source, int size)
        {
            for (var i = 0; i < source.Count; i += size)
            {
                var length = Math.Min(size, source.Count - i);
                var chunk = new List<T>(length);
                for (var j = 0; j < length; j++)
                {
                    chunk.Add(source[i + j]);
                }

                yield return chunk;
            }
        }
    }
}
