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
using PhantasmaPhoenix.Unity.Core.Logging;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Numerics;

namespace Poltergeist
{
    public partial class AccountManager : MonoBehaviour
    {
        public static readonly int MinPasswordLength = 6;
        public static readonly int MaxPasswordLength = 32;
        public static readonly int MinAccountNameLength = 3;
        public static readonly int MaxAccountNameLength = 16;
        public string WalletIdentifier => "PGL" + UnityEngine.Application.version;

        public Settings Settings { get; private set; }

        /// <summary>Chain fee parameters, cached per RPC endpoint; every estimate reads them from here.</summary>
        public WalletGasConfigProvider GasConfigProvider { get; private set; }

        /// <summary>Prices the Carbon transactions the wallet builds itself.</summary>
        public WalletCarbonFeeEstimator CarbonFeeEstimator { get; private set; }

        /// <summary>Builds and prices the VM scripts the wallet sends itself.</summary>
        public WalletScriptFeeEstimator ScriptFeeEstimator { get; private set; }

        /// <summary>Quotes the transactions a dapp sends through Phantasma Link.</summary>
        public WalletDappFeeEstimator DappFeeEstimator { get; private set; }

        public List<Account> Accounts { get; private set; }
        public bool AccountsAreReadyToBeUsed = false;


        // No account is selected until the user opens one. Otherwise the wallet would open some
        // account by itself at startup.
        private int _selectedAccountIndex = -1;
        public int CurrentIndex => _selectedAccountIndex;
        public Account CurrentAccount => HasSelection ? Accounts[_selectedAccountIndex] : new Account() { };
        public string CurrentPasswordHash;
        public string CurrentWif => Accounts[_selectedAccountIndex].GetWif(CurrentPasswordHash);

        /// <summary>The keys that sign the wallet's own transactions. There is one, and it belongs
        /// to the selected account.</summary>
        /// <remarks>
        /// A fee plan is made for the signatures the transaction will carry, and each signature is
        /// billed. The plan and the signing therefore have to use the same keys. This property is
        /// those keys.
        /// </remarks>
        public IKeyPair[] SigningKeys => new IKeyPair[] { PhantasmaKeys.FromWIF(CurrentWif) };

        public bool HasSelection => Accounts != null && _selectedAccountIndex >= 0 && _selectedAccountIndex < Accounts.Count();

        private Dictionary<PlatformKind, AccountState> _states = new Dictionary<PlatformKind, AccountState>();
        private readonly Dictionary<(PlatformKind platform, string symbol), List<TokenDataResult>> _nfts = new();
        private readonly Dictionary<(PlatformKind platform, string symbol), Dictionary<string, IRom>> _roms = new();
        private readonly Dictionary<(PlatformKind platform, string symbol), bool> _nftDescriptionsLoaded = new();
        private readonly object _nftCacheLock = new object();
        private readonly object _nftRefreshLock = new object();
        private readonly Dictionary<(PlatformKind platform, string symbol), int> _nftRefreshCounts = new();
        private Dictionary<PlatformKind, HistoryEntry[]> _history = new Dictionary<PlatformKind, HistoryEntry[]>();
        private readonly Dictionary<PlatformKind, RefreshStatus> _refreshStatus = new Dictionary<PlatformKind, RefreshStatus>();

        // Counts up whenever the selected account changes. An answer that arrives late can then be
        // recognised as belonging to an account the user has left.
        private readonly object _accountSessionLock = new object();
        private long _accountSessionId;
        private CancellationTokenSource _accountSessionCts = new CancellationTokenSource();

        // Counts up whenever the NFT refresh for one platform and symbol is asked for again. An
        // update that arrives late for an older request is then recognised and dropped.
        private readonly object _nftSessionLock = new object();
        private readonly Dictionary<(PlatformKind platform, string symbol), long> _nftSessionIds = new();

        private readonly struct AccountSession
        {
            public AccountSession(long id, int accountIndex, string phaAddress, string neoAddress, string ethAddress, CancellationToken token)
            {
                Id = id;
                AccountIndex = accountIndex;
                PhaAddress = phaAddress;
                NeoAddress = neoAddress;
                EthAddress = ethAddress;
                Token = token;
            }

            public long Id { get; }
            public int AccountIndex { get; }
            public string PhaAddress { get; }
            public string NeoAddress { get; }
            public string EthAddress { get; }
            public CancellationToken Token { get; }

            public string GetAddress(PlatformKind platform)
            {
                switch (platform)
                {
                    case PlatformKind.Phantasma:
                        return PhaAddress;
                    case PlatformKind.Neo:
                        return NeoAddress;
                    case PlatformKind.Ethereum:
                    case PlatformKind.BSC:
                        return EthAddress;
                    default:
                        return null;
                }
            }
        }

        public event Action<PlatformKind> BalancesRefreshStarted;
        public event Action<PlatformKind> BalancesUpdated;
        public event Action<PlatformKind, string> NftsUpdated;
        public event Action<PlatformKind, string> NftsRefreshStarted;
        public event Action<PlatformKind> HistoryUpdated;
        public event Action<PlatformKind> HistoryRefreshStarted;

        public PlatformKind CurrentPlatform { get; set; }
        public AccountState CurrentState => _states.ContainsKey(CurrentPlatform) ? _states[CurrentPlatform] : null;
        public List<TokenDataResult> CurrentNfts
        {
            get
            {
                List<TokenDataResult> current = null;

                lock (_nftCacheLock)
                {
                    foreach (var entry in _nfts)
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

                return current;
            }
        }
        public HistoryEntry[] CurrentHistory => _history.ContainsKey(CurrentPlatform) ? _history[CurrentPlatform] : null;

        public AccountState MainState => _states.ContainsKey(PlatformKind.Phantasma) ? _states[PlatformKind.Phantasma] : null;

        private TtrsNftSortMode currentTtrsNftsSortMode = TtrsNftSortMode.None;
        private NftSortMode currentNftsSortMode = NftSortMode.None;
        private SortDirection currentNftsSortDirection = SortDirection.None;

        public static AccountManager Instance { get; private set; }

        public string Status { get; private set; }
        public bool Ready => Status == "ok";
        public bool BalanceRefreshing => _refreshStatus.ContainsKey(CurrentPlatform) ? _refreshStatus[CurrentPlatform].BalanceRefreshing : false;
        public bool NftsRefreshing => AnyNftRefreshing(CurrentPlatform);
        public bool HistoryRefreshing
        {
            get
            {
                lock (_refreshStatus)
                {
                    // The history is read for Phantasma alone today. Using the combined state here
                    // stops the screen from refreshing itself in a loop when CurrentPlatform points
                    // at another chain. That loop used to end in a stack overflow.
                    foreach (var status in _refreshStatus.Values)
                    {
                        if (status.HistoryRefreshing)
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }
        public PhantasmaAPI phantasmaApi { get; private set; }

        public static PlatformKind[] AvailablePlatforms { get; private set; }
        public static PlatformKind MergeAvailablePlatforms()
        {
            var platforms = PlatformKind.None;
            foreach (var platform in AccountManager.AvailablePlatforms)
            {
                platforms |= platform;
            }
            return platforms;
        }


        public static readonly int SoulMasterStakeAmount = 50000;

        private bool tokensReinitInProgress;
        private bool refreshBalancesAfterTokenReload;
        private bool refreshBalancesAfterTokenReloadForce;
        private Action refreshBalancesAfterTokenReloadCallback;

        private void Awake()
        {
            Instance = this;
            _hiddenWallets = new HiddenWalletStore(() => Accounts);
            _priceCache = new TokenPriceCache(() => Settings.currency, () => { if (HasSelection) RefreshBalances(false); });
            // Built before RpcHealth. UpdateAPIs clears the cached gas config, and RpcHealth is
            // what calls UpdateAPIs when it moves to another endpoint.
            GasConfigProvider = new WalletGasConfigProvider(() => phantasmaApi);
            // The three estimators share one dry run, and so one gas config and one node client.
            var feeDryRun = new WalletFeeDryRun(GasConfigProvider, () => phantasmaApi, () => WalletIdentifier);
            CarbonFeeEstimator = new WalletCarbonFeeEstimator(feeDryRun, () => Settings.feeOfferMarginPercent);
            ScriptFeeEstimator = new WalletScriptFeeEstimator(feeDryRun, () => Settings.feeOfferMarginPercent,
                () => CurrentState?.GetAvailableAmount(DomainSettings.FuelTokenSymbol) ?? BigInteger.Zero);
            DappFeeEstimator = new WalletDappFeeEstimator(feeDryRun);
            _rpcHealth = new RpcHealth(() => Settings, () => UpdateAPIs());
            Settings = WalletRuntime.GetSettings();

            // Lets the Carbon description reader fetch one token by its carbon id. That is needed
            // when a description names a token created after the last full token list was loaded.
            // Without it the WalletLink signing prompt would fail outright.
            DescriptionUtils.MissingCarbonTokenLoader = TryLoadMissingTokenByCarbonIdAsync;

            Status = "Initializing wallet...";


            var platforms = new List<PlatformKind>();
            platforms.Add(PlatformKind.Phantasma);
            platforms.Add(PlatformKind.Neo);
            platforms.Add(PlatformKind.Ethereum);
            platforms.Add(PlatformKind.BSC);

            AvailablePlatforms = platforms.ToArray();

            // Connects the UI signal hub to these events as soon as AccountManager is ready.
            Poltergeist.Wallet.WalletApplicationContext.Instance?.UiSignals?.EnsureSubscribed();
        }

        public const string WalletVersionTag = "wallet.list.version";
        public const string WalletTag = "wallet.list";


        public bool accountBalanceNotLoaded = true;
        public bool accountHistoryNotLoaded = true;

        public void SelectAccount(int index)
        {
            if (_selectedAccountIndex != index)
            {
                AdvanceAccountSession();
            }

            _selectedAccountIndex = index;
            CurrentPasswordHash = "";

            // While the wallet runs, every account offers all supported platforms, because every
            // address derives from its one WIF. A stored account that lacks the newer flags is
            // therefore corrected in memory when it is selected.
            // The old code wrote those flags back, which rewrote PlayerPrefs on every selection and
            // gained nothing. The stored field stays, so older builds can still read the data.
            var normalizedAccount = Accounts[_selectedAccountIndex];
            normalizedAccount.platforms = MergeAvailablePlatforms();
            Accounts[_selectedAccountIndex] = normalizedAccount;

            // The wallet works on Phantasma. The other platforms exist as addresses derived from
            // the same key, which the user needs for key export, proof of address and explorer
            // links. A dapp can also ask to sign for one of them, and the Link layer then switches
            // the current platform on purpose.
            CurrentPlatform = PlatformKind.Phantasma;
            _states.Clear();
            lock (_nftCacheLock)
            {
                _nfts.Clear();
                _roms.Clear();
            }
            ResetNftSession();
            _history.Clear(); // Drop cached history so a newly selected wallet never shows transactions from a previous session.
            _refreshStatus.Clear(); // Reset refresh flags/errors to avoid carrying over stale state between wallets.

            accountBalanceNotLoaded = true;
            accountHistoryNotLoaded = true;
        }

        public void UnselectAccount()
        {
            if (_selectedAccountIndex != -1)
            {
                AdvanceAccountSession();
            }

            _selectedAccountIndex = -1;

            // Revokes every dapp connected to this account through the legacy Phantasma Link.
            if (_states.ContainsKey(PlatformKind.Phantasma))
            {
                var link = LinkConnectorHost.Instance.PhantasmaLink;

                var state = _states[PlatformKind.Phantasma];
                foreach (var entry in state.dappTokens)
                {
                    link.Revoke(entry.Key, entry.Value);
                }
            }

            // Leaving the account locks the wallet for Link v5 (spec §7): the sessions with the
            // lifetime "session" end, the others stay bound to this account and serve it again when
            // it is selected. A session ends for good on a revoke, at the end of its lifetime, and
            // when its account is deleted.
            LinkConnectorHost.Instance?.OnWalletLocked();

            _states.Clear();
            lock (_nftCacheLock)
            {
                _nfts.Clear();
                _roms.Clear();
            }
            ResetNftSession();
            _history.Clear(); // Ensure no history entries leak into the next wallet session.
            TtrsStore.Clear();
            GameStore.Clear();
            NftImages.Clear();
            _refreshStatus.Clear();
        }

        private const int maxChecks = 12; // Timeout after 36 seconds

        public void BlankState()
        {
            // Drops the cached state of every platform and puts an empty one in its place, with no
            // balances and no flags, for every platform this account supports. A fresh load follows.
            _states.Clear();
            foreach (var platform in CurrentAccount.platforms.Split())
            {
                _states[platform] = new AccountState()
                {
                    platform = platform,
                    address = GetAddress(CurrentIndex, platform),
                    balances = Array.Empty<Balance>(),
                    flags = AccountFlags.None,
                    name = ValidationUtils.ANONYMOUS_NAME,
                };
            }
        }

        internal void InitDemoAccounts(NexusKind nexusKind)
        {
            var accounts = new List<Account>();

            this.Accounts = accounts;
            SaveAccounts();
        }

        internal void DeleteAll()
        {
            this.Accounts = new List<Account>();
        }

        public void UpdateOpenAccount()
        {
            var selectedAccount = CurrentAccount;
            // Runs on every balance refresh and after every correct password. An account already
            // marked as version 3, with its N3 address derived, has nothing left to migrate. The
            // key derivation and the full rewrite of PlayerPrefs that SaveAccounts does are then
            // skipped. AssignAddressesFromWif keeps the N3 address correct when the WIF is replaced.
            if (selectedAccount.version == 3 && !string.IsNullOrEmpty(selectedAccount.neoAddressN3))
            {
                return;
            }

            var neoKeys = PhantasmaPhoenix.InteropChains.Legacy.Neo2.NeoKeys.FromWIF(CurrentWif);
            selectedAccount.neoAddressN3 = neoKeys.AddressN3;
            selectedAccount.neoAddress = neoKeys.Address;
            selectedAccount.version = 3;
            Accounts[CurrentIndex] = selectedAccount;
            SaveAccounts();
        }
    }
}
