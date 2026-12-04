using System;
using System.Collections.Generic;
using System.Linq;
using PhantasmaPhoenix.RPC.Models;
using Poltergeist;
using Poltergeist.Wallet;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds filtered/paged NFT view snapshots for wallet UI layers.
    /// </summary>
    public sealed class WalletNftViewBuilder
    {
        public WalletNftViewSnapshot Build(WalletNftSource source, string symbol, WalletNftViewState viewState)
        {
            if (viewState == null)
            {
                viewState = new WalletNftViewState();
            }

            return Build(source, symbol, viewState.FilterName, viewState.FilterType, viewState.FilterRarity, viewState.FilterMinted, viewState.PageSize, viewState.PageNumber);
        }

        public WalletNftViewSnapshot Build(WalletNftSource source, string symbol, string filterName, ttrsNftType filterType, ttrsNftRarity filterRarity, nftMinted filterMinted, int pageSize, int pageNumber)
        {
            if (source == null)
            {
                return new WalletNftViewSnapshot(true, true, "NFT source is not available yet.", 0, 0, 0, Array.Empty<TokenDataResult>(), Array.Empty<string>());
            }

            pageSize = Math.Max(1, pageSize);

            var nfts = source.GetNfts(symbol);
            var isRefreshing = source.IsRefreshingForSymbol(symbol);

            if (nfts == null)
            {
                var error = source.RpcAvailablePhantasma == 0
                    ? "Please check your internet connection. All Phantasma RPC servers are unavailable."
                    : "Loading NFTs...";

                return new WalletNftViewSnapshot(isRefreshing, true, error, 0, 0, 0, Array.Empty<TokenDataResult>(), Array.Empty<string>());
            }

            // A collection that is only partly loaded cannot be sorted or filtered by attribute in
            // the wallet without loading all of it, and avoiding that is the whole point of reading
            // it page by page.
            // It is therefore shown in the order the chain stores it, with pages counted against the
            // real number owned, and the screen asks for more pages as the user moves through it.
            // The screen hides the sort and filter controls while this is the case.
            if (!source.AreFullyLoaded(symbol))
            {
                var totalOwned = Math.Max(source.GetTotalCount(symbol), nfts.Count);
                var ownedPageCount = totalOwned == 0 ? 0 : totalOwned / pageSize + (totalOwned % pageSize > 0 ? 1 : 0);
                var ownedPage = ownedPageCount == 0 ? 0 : Math.Max(0, Math.Min(ownedPageCount - 1, pageNumber));
                var pageStart = pageSize * ownedPage;
                var pageItems = nfts.Skip(pageStart).Take(pageSize).ToList();
                var loadedPageIds = pageItems.Select(x => x.Id).ToList();
                return new WalletNftViewSnapshot(isRefreshing, false, string.Empty, totalOwned, ownedPage, ownedPageCount, pageItems, loadedPageIds);
            }

            source.SortTtrsNfts(symbol);
            nfts = source.GetNfts(symbol) ?? nfts;

            var filtered = new List<TokenDataResult>();

            foreach (var x in nfts)
            {
                if (!source.TryGetMetadata(symbol, x.Id, out var meta) || !meta.HasValue)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filterName) && meta.Name.IndexOf(filterName, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                if (filterType != ttrsNftType.All && !string.Equals(meta.Type, filterType.ToString(), StringComparison.Ordinal))
                {
                    continue;
                }

                if (filterRarity != ttrsNftRarity.All && meta.Rarity != (int)filterRarity)
                {
                    continue;
                }

                if (!MintedFilterMatch(filterMinted, meta.MintDate))
                {
                    continue;
                }

                filtered.Add(x);
            }

            var total = filtered.Count;
            var pageCount = total == 0 ? 0 : total / pageSize + (total % pageSize > 0 ? 1 : 0);
            var clampedPage = pageCount == 0 ? 0 : Math.Max(0, Math.Min(pageCount - 1, pageNumber));

            var start = pageSize * clampedPage;
            var end = Math.Min(pageSize * (clampedPage + 1), total);
            var pageIds = filtered.Skip(start).Take(end - start).Select(x => x.Id).ToList();

            return new WalletNftViewSnapshot(isRefreshing, false, string.Empty, total, clampedPage, pageCount, filtered, pageIds);
        }

        private bool MintedFilterMatch(nftMinted filterMinted, DateTime date)
        {
            if (filterMinted == nftMinted.All)
            {
                return true;
            }

            if (filterMinted == nftMinted.Last_15_Mins && DateTime.Compare(date, DateTime.Now.AddMinutes(-15)) >= 0)
            {
                return true;
            }

            if (filterMinted == nftMinted.Last_Hour && DateTime.Compare(date, DateTime.Now.AddHours(-1)) >= 0)
            {
                return true;
            }

            if (filterMinted == nftMinted.Last_24_Hours && DateTime.Compare(date, DateTime.Now.AddDays(-1)) >= 0)
            {
                return true;
            }

            if (filterMinted == nftMinted.Last_Week && DateTime.Compare(date, DateTime.Now.AddDays(-7)) >= 0)
            {
                return true;
            }

            if (filterMinted == nftMinted.Last_Month && DateTime.Compare(date, DateTime.Now.AddMonths(-1)) >= 0)
            {
                return true;
            }

            return false;
        }
    }
}
