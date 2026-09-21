using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.Modules;
using PhantasmaPhoenix.Unity.Core.Logging;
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

        internal const string MissingCarbonAddressError = "NFT data is missing the Carbon address. Refresh the NFT list and try again.";
        internal const string InvalidCarbonAddressError = "NFT Carbon address is invalid. Refresh the NFT list and try again.";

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

        /// <summary>
        /// Reads the Carbon token id and the instance ids of the selected NFTs. Returns false and a
        /// message for the user when one of them cannot be addressed.
        /// </summary>
        /// <remarks>
        /// A native message names an NFT by the token id and the instance id, which the wallet
        /// keeps packed in one address per item. A script names it by the long id instead, so this
        /// is only needed by the paths that build a message.
        /// The id read from the item itself wins over the one from the token list. They differ
        /// while the token list is stale, and the item is the one the chain will look up.
        /// </remarks>
        public bool TryResolveInstances(string symbol, IReadOnlyList<string> nftIds, AccountManager accountManager,
            out ulong tokenCarbonId, out ulong[] instanceIds, out string error)
        {
            tokenCarbonId = 0;
            instanceIds = Array.Empty<ulong>();
            error = null;

            if (accountManager == null || nftIds == null || nftIds.Count == 0)
            {
                error = "No NFTs selected.";
                return false;
            }

            tokenCarbonId = Tokens.GetTokenCarbonId(symbol, accountManager.CurrentPlatform);
            var resolved = new ulong[nftIds.Count];
            ulong? fromItems = null;

            for (var i = 0; i < nftIds.Count; i++)
            {
                var tokenData = accountManager.GetNft(symbol, nftIds[i]);
                if (string.IsNullOrWhiteSpace(tokenData?.carbonNftAddress))
                {
                    Log.WriteWarning($"[NFT] {symbol}: item {nftIds[i]} carries no Carbon address, so it cannot be put into a message.");
                    error = MissingCarbonAddressError;
                    return false;
                }

                ulong itemTokenId;
                ulong instanceId;
                try
                {
                    TokenHelperExtensions.UnpackNftAddress(tokenData.carbonNftAddress, out itemTokenId, out instanceId);
                }
                catch (Exception)
                {
                    Log.WriteWarning($"[NFT] {symbol}: the Carbon address of item {nftIds[i]} cannot be read.");
                    error = InvalidCarbonAddressError;
                    return false;
                }

                if (fromItems == null)
                {
                    fromItems = itemTokenId;
                }
                else if (fromItems.Value != itemTokenId)
                {
                    Log.WriteWarning($"[NFT] {symbol}: the selection mixes Carbon token ids {fromItems.Value} and {itemTokenId}.");
                    error = "Selected NFTs belong to different Carbon token ids. Please handle them separately.";
                    return false;
                }

                resolved[i] = instanceId;
            }

            if (fromItems.HasValue && fromItems.Value != tokenCarbonId)
            {
                Log.WriteWarning($"[NFT] {symbol}: token list says Carbon token id {tokenCarbonId}, the items say {fromItems.Value}. Using the one from the items.");
                tokenCarbonId = fromItems.Value;
            }

            instanceIds = resolved;
            return true;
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
            var ids = nftIds as IReadOnlyList<string> ?? nftIds?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
            var descBuilder = new StringBuilder();

            // A selection of many NFTs used to print one line per item, so 78 items filled the
            // confirmation dialog with 80 lines. An abbreviated id gives the user nothing he can
            // check against, and the count does. The burn path next to this one already names the
            // count alone. One NFT keeps the detailed line, because there the id and the mint are
            // worth reading.
            if (ids.Count == 1)
            {
                var nftId = ids[0];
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

                descBuilder.AppendLine($"Transfer {symbol} NFTs");
                // AbbreviateMiddle returns a short id unchanged. The two calls to Substring that
                // used to be here threw on any id shorter than 10 characters.
                descBuilder.AppendLine($"#{WalletTextFormatter.AbbreviateMiddle(nftId, 5, 5)}{nftDescription}");
            }
            else
            {
                descBuilder.AppendLine($"Transfer {ids.Count} {symbol} NFTs");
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
