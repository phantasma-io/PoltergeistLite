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
using PhantasmaPhoenix.RPC.Types;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.NFT;
using PhantasmaPhoenix.NFT.Extensions;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Unity.Core.Logging;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Numerics;

namespace Poltergeist
{
    public partial class AccountManager
    {
        // The largest collection the wallet still loads in full. That takes a few pages, and it
        // keeps every feature that needs the whole set: sorting in the wallet, filters and jumping
        // straight to a page.
        // A larger collection is read page by page, on demand, in the order the chain stores it.
        // No code path may ever walk through a collection of unknown size. That is exactly what
        // broke the old getAccount record.
        public const int EagerNftLoadThreshold = 500;

        // The node serves at most 50 items per page when the extended form is requested. That form
        // carries the properties of each item, which is what the NFT grid draws. One such page
        // replaces fifty separate getNFT requests.
        private const uint NftPageSize = 50;

        // The number of extra pages one loading pass may read beyond the minimum it needs. Some
        // endpoints return short or empty pages and still hand back a cursor.
        // The walk is limited by what was asked for, so a broken endpoint cannot keep the wallet
        // reading pages without end.
        private const int NftPageBudgetSlack = 8;

        /// <summary>Where the walk through one collection's pages stopped, so it can go on.</summary>
        private sealed class NftPageProgress
        {
            public string Cursor = string.Empty;
            public bool Exhausted;
            // How many items the walk has to reach. RequestNftsUpTo raises it while a walk runs.
            public int RequiredCount;
            public bool WalkerRunning;
        }

        private readonly Dictionary<(PlatformKind platform, string symbol), NftPageProgress> _nftPageProgress = new();

        /// <summary>
        /// The number of items the account owns, taken from the balance of the token. It is right
        /// however large the collection is, and it does not depend on how many are loaded.
        /// </summary>
        public int GetNftTotalCount(string symbol)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            var balance = CurrentState?.balances?.FirstOrDefault(x => string.Equals(x.Symbol, normalizedSymbol, StringComparison.OrdinalIgnoreCase));
            if (balance == null || balance.Fungible)
            {
                return 0;
            }

            return balance.Available > int.MaxValue ? int.MaxValue : (int)balance.Available;
        }

        /// <summary>
        /// True when every owned item of the collection is in memory. That happens when the walk
        /// reached the last page, or when the number loaded covers the balance. Sorting in the
        /// wallet and filtering by attribute mean something only then.
        /// </summary>
        public bool AreNftsFullyLoaded(string symbol)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            if (string.IsNullOrEmpty(normalizedSymbol))
            {
                return false;
            }

            var key = (CurrentPlatform, normalizedSymbol);
            int loaded;
            lock (_nftCacheLock)
            {
                if (_nftPageProgress.TryGetValue(key, out var progress) && progress.Exhausted)
                {
                    return true;
                }

                loaded = _nfts.TryGetValue(key, out var nfts) && nfts != null ? nfts.Count : 0;
            }

            var total = GetNftTotalCount(normalizedSymbol);
            return total > 0 && loaded >= total;
        }

        /// <summary>
        /// Starts the walk through the collection again, from the first page. A small collection is
        /// loaded in full, see <see cref="EagerNftLoadThreshold"/>. A large one gets only its first
        /// page, and the screen asks for more as the user pages through it.
        /// </summary>
        public void RefreshNft(bool force, string symbol)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            var cacheAddress = CurrentState?.address;
            if (string.IsNullOrEmpty(normalizedSymbol))
            {
                return;
            }

            Log.Write($"[NFT] RefreshNft start force={force} symbol={symbol} currentPlatform={CurrentPlatform}");

            // A forced refresh drops the stored NFT descriptions, so the list is read from the chain
            // again. It leaves the images alone. An image is named by the NFT it belongs to and by
            // its own address, so the copy on disk stays correct however the list changes, and a
            // changed address is a different image and is fetched on its own. Dropping them here
            // made every refresh re-download every image of the token at once, and a public IPFS
            // gateway answers a burst like that with "429 Too Many Requests", which left the whole
            // list without pictures. The Clear cache button in the settings is the way to throw
            // them away on purpose.
            if (force)
            {
                if (normalizedSymbol == "TTRS")
                    TtrsStore.Clear();
                else if (normalizedSymbol == "GAME")
                    GameStore.Clear();
                else
                    Cache.ClearDataNode("tokens-" + symbol.ToLowerInvariant(), Cache.FileType.JSON, cacheAddress);
            }

            // NFTs exist only on Phantasma. The old loop over the platforms of the account skipped
            // every other entry in any case.
            const PlatformKind platform = PlatformKind.Phantasma;

            // A refresh starts the walk again, with a new cursor and a new list. The list in memory
            // is replaced one page at a time, which keeps the grid responsive. Items that were
            // just minted or transferred therefore appear without a separate comparison pass.
            lock (_nftCacheLock)
            {
                _nftPageProgress[(platform, normalizedSymbol)] = new NftPageProgress();
                _nfts[(platform, normalizedSymbol)] = new List<TokenDataResult>();
                _roms[(platform, normalizedSymbol)] = new Dictionary<string, IRom>();
            }

            SetNftDescriptionsLoaded(platform, normalizedSymbol, false);

            var total = GetNftTotalCount(normalizedSymbol);
            var target = total <= EagerNftLoadThreshold ? total : (int)NftPageSize;
            RequestNftsUpTo(normalizedSymbol, Math.Max(target, 1));
        }

        /// <summary>
        /// Loads at least <paramref name="requiredCount"/> items of the collection, and reads as
        /// many pages as that takes. The NFT screen calls it when the user pages past what is in
        /// memory. Calling it again while a walk runs is safe, because that only raises the number
        /// the walk has to reach.
        /// </summary>
        public void RequestNftsUpTo(string symbol, int requiredCount)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            if (string.IsNullOrEmpty(normalizedSymbol) || requiredCount <= 0)
            {
                return;
            }

            var platform = CurrentPlatform;
            if (platform != PlatformKind.Phantasma)
            {
                return;
            }

            var key = (platform, normalizedSymbol);
            NftPageProgress progress;
            lock (_nftCacheLock)
            {
                if (!_nftPageProgress.TryGetValue(key, out progress))
                {
                    progress = new NftPageProgress();
                    _nftPageProgress[key] = progress;
                }

                if (progress.RequiredCount < requiredCount)
                {
                    progress.RequiredCount = requiredCount;
                }

                if (progress.WalkerRunning || progress.Exhausted)
                {
                    return;
                }

                progress.WalkerRunning = true;
            }

            var session = CaptureAccountSession();
            var nftSessionId = AdvanceNftSession(platform, normalizedSymbol);
            WalkNftPagesAsync(platform, normalizedSymbol, progress, session, nftSessionId).Forget(LogTaskException);
        }

        /// <summary>
        /// Reads pages in the extended form, starting from the stored cursor. It stops when it has
        /// enough items or when the collection ends, and it publishes what it has after every page.
        /// </summary>
        private async Task WalkNftPagesAsync(PlatformKind platform, string normalizedSymbol, NftPageProgress progress, AccountSession session, long nftSessionId)
        {
            var address = CurrentState?.address;
            if (string.IsNullOrEmpty(address))
            {
                lock (_nftCacheLock) { progress.WalkerRunning = false; }
                return;
            }

            BeginNftRefresh(platform, normalizedSymbol);
            NftsRefreshStarted?.Invoke(platform, normalizedSymbol);
            var key = (platform, normalizedSymbol);

            try
            {
                if (!Tokens.GetToken(normalizedSymbol, platform, out var tokenInfo) || tokenInfo.IsFungible())
                {
                    return;
                }

                var pageBudget = NftPageBudgetSlack;
                lock (_nftCacheLock)
                {
                    pageBudget += (int)((progress.RequiredCount + NftPageSize - 1) / NftPageSize);
                }

                while (true)
                {
                    string cursor;
                    int loadedCount;
                    lock (_nftCacheLock)
                    {
                        if (progress.Exhausted)
                        {
                            break;
                        }

                        loadedCount = _nfts.TryGetValue(key, out var loadedList) && loadedList != null ? loadedList.Count : 0;
                        if (loadedCount >= progress.RequiredCount)
                        {
                            break;
                        }

                        cursor = progress.Cursor;
                    }

                    if (pageBudget-- <= 0)
                    {
                        Log.WriteWarning($"[NFT] {normalizedSymbol}: page budget exhausted with {loadedCount} items loaded - endpoint keeps returning short pages.");
                        break;
                    }

                    var page = await AsyncPhantasma.FromApi<CursorPaginatedResult<TokenDataResult[]>>(
                        (onSuccess, onError) => phantasmaApi.GetAccountNFTs(
                            address,
                            normalizedSymbol,
                            0,
                            0,
                            NftPageSize,
                            cursor,
                            true,
                            true,
                            onSuccess,
                            onError,
                            timeout: WebClient.DefaultTimeout,
                            retries: NetworkRetryPolicy.Retries),
                        session.Token);

                    if (!IsNftRequestCurrent(session, platform, normalizedSymbol, nftSessionId))
                    {
                        return;
                    }

                    var items = page?.Result ?? Array.Empty<TokenDataResult>();
                    var newIds = new List<string>(items.Length);
                    lock (_nftCacheLock)
                    {
                        var list = _nfts.TryGetValue(key, out var existing) && existing != null ? existing : new List<TokenDataResult>();
                        var roms = _roms.TryGetValue(key, out var existingRoms) && existingRoms != null ? existingRoms : new Dictionary<string, IRom>();

                        foreach (var item in items)
                        {
                            if (item == null || string.IsNullOrEmpty(item.Id))
                            {
                                continue;
                            }

                            var idx = list.FindIndex(x => string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                            if (idx >= 0)
                            {
                                list[idx] = item;
                            }
                            else
                            {
                                // Adding at the end keeps the order the chain stores the items in.
                                // That is the order a partly loaded collection is shown in.
                                list.Add(item);
                                newIds.Add(item.Id);
                            }

                            roms[item.Id] = item.ParseRom(normalizedSymbol);
                        }

                        _nfts[key] = list;
                        _roms[key] = roms;

                        var nextCursor = page?.Cursor;
                        if (string.IsNullOrEmpty(nextCursor))
                        {
                            progress.Exhausted = true;
                        }
                        else if (string.Equals(nextCursor, progress.Cursor, StringComparison.Ordinal))
                        {
                            // A cursor that comes back the same means the endpoint is not moving
                            // forward. Reading on would never end against a broken endpoint, or
                            // against one that is hostile.
                            Log.WriteWarning($"[NFT] {normalizedSymbol}: endpoint returned a repeating cursor, stopped with {list.Count} items.");
                            progress.Exhausted = true;
                        }
                        else
                        {
                            progress.Cursor = nextCursor;
                        }
                    }

                    // The extra data and the images are fetched for the items of this page alone,
                    // never for the whole collection.
                    if (newIds.Count > 0)
                    {
                        if (normalizedSymbol == "TTRS")
                        {
                            await TtrsStore.LoadStoreNftAsync(newIds.ToArray(), (item) =>
                                {
                                    NftImages.DownloadImageAsync(normalizedSymbol, item.item_info.image_url, item.id, session.Token).Forget(LogTaskException);
                                }, session.Token);
                        }
                        else if (normalizedSymbol == "GAME")
                        {
                            await GameStore.LoadStoreNftAsync(newIds.ToArray(), (item) =>
                                {
                                    NftImages.DownloadImageAsync(normalizedSymbol, item.parsed_rom.img_url, item.ID, session.Token).Forget(LogTaskException);
                                }, session.Token);
                        }
                        else
                        {
                            foreach (var item in items)
                            {
                                if (item != null && !string.IsNullOrEmpty(item.Id))
                                {
                                    NftImages.DownloadImageAsync(normalizedSymbol, item.GetPropertyValue("ImageURL"), item.Id, session.Token).Forget(LogTaskException);
                                }
                            }
                        }

                        if (!IsNftRequestCurrent(session, platform, normalizedSymbol, nftSessionId))
                        {
                            return;
                        }
                    }

                    ReportWalletNft(platform, normalizedSymbol, session, log: false);
                }

                // Sorting by attribute means something only when the whole set is loaded. This flag
                // also decides whether the sort controls on the NFT screen are usable.
                if (AreNftsFullyLoaded(normalizedSymbol))
                {
                    SetNftDescriptionsLoaded(platform, normalizedSymbol, true);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (PhantasmaRequestException ex)
            {
                Log.WriteWarning($"[NFT] {normalizedSymbol}: page fetch failed: {ex.Message}");
                RotateRpcOnWebError(ex);
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"[NFT] {normalizedSymbol}: unexpected error: {ex}");
            }
            finally
            {
                lock (_nftCacheLock)
                {
                    progress.WalkerRunning = false;
                }

                EndNftRefresh(platform, normalizedSymbol);
                if (IsNftRequestCurrent(session, platform, normalizedSymbol, nftSessionId))
                {
                    ReportWalletNft(platform, normalizedSymbol, session);
                }
            }
        }

        public void ResetNftsSorting()
        {
            currentTtrsNftsSortMode = TtrsNftSortMode.None;
            currentNftsSortMode = NftSortMode.None;
            currentNftsSortDirection = SortDirection.None;
        }

        public void SortTtrsNfts(string symbol)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            if (string.IsNullOrEmpty(normalizedSymbol))
            {
                return;
            }

            var key = (CurrentPlatform, normalizedSymbol);
            List<TokenDataResult> nfts;
            lock (_nftCacheLock)
            {
                if (!_nfts.TryGetValue(key, out var cachedNfts) || cachedNfts == null)
                {
                    return;
                }
                nfts = new List<TokenDataResult>(cachedNfts);
            }

            if (!AreNftDescriptionsLoaded(CurrentPlatform, normalizedSymbol)) // We should not sort NFTs if there are no attributes available.
            {
                return;
            }

            if (normalizedSymbol == "TTRS")
            {
                if (currentTtrsNftsSortMode == (TtrsNftSortMode)Settings.ttrsNftSortMode && (int)currentNftsSortDirection == Settings.nftSortDirection)
                    return; // Nothing changed, no need to sort again.

                switch ((TtrsNftSortMode)Settings.ttrsNftSortMode)
                {
                    case TtrsNftSortMode.Number_Date:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => TtrsStore.GetNft(x.Id).mint).ThenBy(x => TtrsStore.GetNft(x.Id).timestamp).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => TtrsStore.GetNft(x.Id).mint).ThenByDescending(x => TtrsStore.GetNft(x.Id).timestamp).ToList();
                        break;
                    case TtrsNftSortMode.Date_Number:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => TtrsStore.GetNft(x.Id).timestamp).ThenBy(x => TtrsStore.GetNft(x.Id).mint).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => TtrsStore.GetNft(x.Id).timestamp).ThenByDescending(x => TtrsStore.GetNft(x.Id).mint).ToList();
                        break;
                    case TtrsNftSortMode.Type_Number_Date:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderByDescending(x => TtrsStore.GetNft(x.Id).item_info.type).ThenBy(x => TtrsStore.GetNft(x.Id).mint).ThenBy(x => TtrsStore.GetNft(x.Id).timestamp).ToList();
                        else
                            nfts = nfts.OrderBy(x => TtrsStore.GetNft(x.Id).item_info.type).ThenByDescending(x => TtrsStore.GetNft(x.Id).mint).ThenByDescending(x => TtrsStore.GetNft(x.Id).timestamp).ToList();
                        break;
                    case TtrsNftSortMode.Type_Date_Number:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderByDescending(x => TtrsStore.GetNft(x.Id).item_info.type).ThenBy(x => TtrsStore.GetNft(x.Id).timestamp).ThenBy(x => TtrsStore.GetNft(x.Id).mint).ToList();
                        else
                            nfts = nfts.OrderBy(x => TtrsStore.GetNft(x.Id).item_info.type).ThenByDescending(x => TtrsStore.GetNft(x.Id).timestamp).ThenByDescending(x => TtrsStore.GetNft(x.Id).mint).ToList();
                        break;
                    case TtrsNftSortMode.Type_Rarity: // And also Number and Date as last sorting parameters.
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderByDescending(x => TtrsStore.GetNft(x.Id).item_info.type).ThenByDescending(x => TtrsStore.GetNft(x.Id).item_info.rarity).ThenBy(x => TtrsStore.GetNft(x.Id).mint).ThenBy(x => TtrsStore.GetNft(x.Id).timestamp).ToList();
                        else
                            nfts = nfts.OrderBy(x => TtrsStore.GetNft(x.Id).item_info.type).ThenBy(x => TtrsStore.GetNft(x.Id).item_info.rarity).ThenByDescending(x => TtrsStore.GetNft(x.Id).mint).ThenByDescending(x => TtrsStore.GetNft(x.Id).timestamp).ToList();
                        break;
                }

                lock (_nftCacheLock)
                {
                    _nfts[key] = nfts;
                }
                currentTtrsNftsSortMode = (TtrsNftSortMode)Settings.ttrsNftSortMode;
            }
            else if (normalizedSymbol == "GAME")
            {
                if (currentNftsSortMode == (NftSortMode)Settings.nftSortMode && (int)currentNftsSortDirection == Settings.nftSortDirection)
                    return; // Nothing changed, no need to sort again.

                switch ((NftSortMode)Settings.nftSortMode)
                {
                    case NftSortMode.Name:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => GameStore.GetNft(x.Id).meta?.name_english).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => GameStore.GetNft(x.Id).meta?.name_english).ToList();
                        break;
                    case NftSortMode.Number_Date:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => GameStore.GetNft(x.Id).mint).ThenBy(x => GameStore.GetNft(x.Id).parsed_rom.timestampDT()).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => GameStore.GetNft(x.Id).mint).ThenByDescending(x => GameStore.GetNft(x.Id).parsed_rom.timestampDT()).ToList();
                        break;
                    case NftSortMode.Date_Number:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => GameStore.GetNft(x.Id).parsed_rom.timestampDT()).ThenBy(x => GameStore.GetNft(x.Id).mint).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => GameStore.GetNft(x.Id).parsed_rom.timestampDT()).ThenByDescending(x => GameStore.GetNft(x.Id).mint).ToList();
                        break;
                }

                lock (_nftCacheLock)
                {
                    _nfts[key] = nfts;
                }
                currentNftsSortMode = (NftSortMode)Settings.nftSortMode;
            }
            else
            {
                if (currentNftsSortMode == (NftSortMode)Settings.nftSortMode && (int)currentNftsSortDirection == Settings.nftSortDirection)
                    return; // Nothing changed, no need to sort again.

                // Some collections return items without their data, or with a placeholder while the
                // rest is still loading. Sorting has to stay stable and must never throw, so the
                // keys below fall back to safe values and the items stay visible.
                string GetMintSortKey(string id)
                {
                    var token = GetNft(normalizedSymbol, id);
                    return string.IsNullOrWhiteSpace(token?.Mint) ? "0" : token.Mint;
                }

                string GetNameSortKey(string id)
                {
                    var rom = GetNftRom(normalizedSymbol, id);
                    return rom == null || rom.IsEmpty() ? string.Empty : (rom.GetName() ?? string.Empty);
                }

                DateTime GetDateSortKey(string id)
                {
                    var rom = GetNftRom(normalizedSymbol, id);
                    return rom == null || rom.IsEmpty() ? DateTime.MinValue : rom.GetDate();
                }

                switch ((NftSortMode)Settings.nftSortMode)
                {
                    case NftSortMode.Name:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => GetNameSortKey(x.Id)).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => GetNameSortKey(x.Id)).ToList();
                        break;
                    case NftSortMode.Number_Date:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => GetMintSortKey(x.Id)).ThenBy(x => GetDateSortKey(x.Id)).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => GetMintSortKey(x.Id)).ThenByDescending(x => GetDateSortKey(x.Id)).ToList();
                        break;
                    case NftSortMode.Date_Number:
                        if (Settings.nftSortDirection == (int)SortDirection.Ascending)
                            nfts = nfts.OrderBy(x => GetDateSortKey(x.Id)).ThenBy(x => GetMintSortKey(x.Id)).ToList();
                        else
                            nfts = nfts.OrderByDescending(x => GetDateSortKey(x.Id)).ThenByDescending(x => GetMintSortKey(x.Id)).ToList();
                        break;
                }

                lock (_nftCacheLock)
                {
                    _nfts[key] = nfts;
                }
                currentNftsSortMode = (NftSortMode)Settings.nftSortMode;
            }

            currentNftsSortDirection = (SortDirection)Settings.nftSortDirection;
        }

        public TokenDataResult GetNft(string id)
        {
            var nfts = CurrentNfts;
            return nfts?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public List<TokenDataResult> GetNfts(string symbol)
        {
            return GetNfts(CurrentPlatform, symbol);
        }

        public List<TokenDataResult> GetNfts(PlatformKind platform, string symbol)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            if (string.IsNullOrEmpty(normalizedSymbol))
            {
                return null;
            }

            var key = (platform, normalizedSymbol);
            lock (_nftCacheLock)
            {
                return _nfts.TryGetValue(key, out var nfts) ? nfts : null;
            }
        }

        /// <summary>
        /// Drops instances the account no longer owns from the list held in memory, and tells the
        /// screens to redraw. Returns the number of instances that were there.
        /// </summary>
        /// <remarks>
        /// It is called right after a transfer or a burn is confirmed. The chain has settled the
        /// transaction by then, but the index the wallet reads the list from lags behind it, so a
        /// list read again at that moment still carries what was just sent. Waiting for the index
        /// would leave the user looking at items they no longer own, which is what the Refresh
        /// button was being pressed for.
        /// The next full read of the list is still the authority. This only removes what the wallet
        /// itself just sent away.
        /// </remarks>
        public int ForgetNfts(string symbol, IEnumerable<string> ids)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            var gone = ids?.Where(x => !string.IsNullOrEmpty(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(normalizedSymbol) || gone == null || gone.Count == 0)
            {
                return 0;
            }

            var key = (CurrentPlatform, normalizedSymbol);
            var removed = 0;
            lock (_nftCacheLock)
            {
                if (_nfts.TryGetValue(key, out var nfts) && nfts != null)
                {
                    removed = nfts.RemoveAll(x => x != null && gone.Contains(x.Id));
                }

                if (_roms.TryGetValue(key, out var roms) && roms != null)
                {
                    foreach (var id in gone)
                    {
                        roms.Remove(id);
                    }
                }
            }

            if (removed > 0)
            {
                // The stored copy would put them back on the next start, before the first read of
                // the list finishes.
                Cache.ClearDataNode("tokens-" + normalizedSymbol.ToLowerInvariant(), Cache.FileType.JSON, CurrentState?.address);
                Log.Write($"[NFT] {normalizedSymbol}: {removed} instance(s) removed from the list after they were sent");
                NftsUpdated?.Invoke(CurrentPlatform, normalizedSymbol);
            }

            return removed;
        }

        public TokenDataResult GetNft(string symbol, string id)
        {
            var nfts = GetNfts(symbol);
            return nfts?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public IRom GetNftRom(string symbol, string id)
        {
            var normalizedSymbol = NormalizeNftSymbol(symbol);
            if (string.IsNullOrEmpty(normalizedSymbol) || string.IsNullOrEmpty(id))
            {
                return null;
            }

            var key = (CurrentPlatform, normalizedSymbol);
            lock (_nftCacheLock)
            {
                if (_roms.TryGetValue(key, out var roms) && roms != null && roms.TryGetValue(id, out var rom))
                {
                    return rom;
                }
            }

            return null;
        }

        public IRom GetNftRom(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            Dictionary<string, IRom> current = null;
            lock (_nftCacheLock)
            {
                foreach (var entry in _roms)
                {
                    if (entry.Key.platform != CurrentPlatform)
                    {
                        continue;
                    }

                    if (current != null)
                    {
                        return null;
                    }

                    current = entry.Value;
                }
            }

            if (current != null && current.TryGetValue(id, out var rom))
            {
                return rom;
            }

            return null;
        }

        public async Task<ValidationResult<TokenDataResult>> LoadDebugNftAsync(string symbol, string tokenId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(tokenId))
            {
                return ValidationResult<TokenDataResult>.Fail("NFT symbol and token id are required.");
            }

            if (phantasmaApi == null)
            {
                return ValidationResult<TokenDataResult>.Fail("RPC client is not ready.");
            }

            tokenId = tokenId.Trim();

            var normalizedSymbol = NormalizeNftSymbol(symbol);
            if (string.IsNullOrEmpty(normalizedSymbol))
            {
                return ValidationResult<TokenDataResult>.Fail("NFT symbol is invalid.");
            }

            TokenDataResult tokenData;
            try
            {
                tokenData = await AsyncPhantasma.FromApi<TokenDataResult>(
                    (onSuccess, onError) => phantasmaApi.GetNFT(
                        normalizedSymbol,
                        tokenId,
                        true,
                        onSuccess,
                        onError,
                        timeout: WebClient.DefaultTimeout,
                        retries: NetworkRetryPolicy.Retries),
                    cancellationToken);
            }
            catch (PhantasmaRequestException ex)
            {
                Log.WriteWarning($"[NFT][Debug] GetNFT failed for {normalizedSymbol}:{tokenId}: {ex.Message}");
                return ValidationResult<TokenDataResult>.Fail($"Failed to load NFT: {ex.Message}");
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"[NFT][Debug] GetNFT failed for {normalizedSymbol}:{tokenId}: {ex}");
                return ValidationResult<TokenDataResult>.Fail("Failed to load NFT.");
            }

            if (tokenData == null || string.IsNullOrWhiteSpace(tokenData.Id))
            {
                return ValidationResult<TokenDataResult>.Fail("NFT not found.");
            }

            IRom rom = null;
            try
            {
                rom = tokenData.ParseRom(normalizedSymbol);
            }
            catch (Exception ex)
            {
                Log.WriteWarning($"[NFT][Debug] Failed to parse ROM for {normalizedSymbol}:{tokenId}: {ex.Message}");
            }

            var key = (CurrentPlatform, normalizedSymbol);
            lock (_nftCacheLock)
            {
                var workingNfts = _nfts.TryGetValue(key, out var cachedNfts) && cachedNfts != null
                    ? new List<TokenDataResult>(cachedNfts)
                    : new List<TokenDataResult>();

                var idx = workingNfts.FindIndex(x => string.Equals(x.Id, tokenData.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    workingNfts[idx] = tokenData;
                }
                else
                {
                    workingNfts.Add(tokenData);
                }

                _nfts[key] = workingNfts;

                if (rom != null && !rom.IsEmpty())
                {
                    var workingRoms = _roms.TryGetValue(key, out var cachedRoms) && cachedRoms != null
                        ? new Dictionary<string, IRom>(cachedRoms)
                        : new Dictionary<string, IRom>();
                    workingRoms[tokenData.Id] = rom;
                    _roms[key] = workingRoms;
                }
            }

            NftsUpdated?.Invoke(CurrentPlatform, normalizedSymbol);
            return ValidationResult<TokenDataResult>.Ok(tokenData);
        }

    }
}
