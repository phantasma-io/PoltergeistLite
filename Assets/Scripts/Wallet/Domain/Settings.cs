using System;
using UnityEngine;
using System.Numerics;
using System.Text.RegularExpressions;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Unity.Core.Logging;
using System.Globalization;

namespace Poltergeist
{
    public enum NexusKind
    {
        Unknown,
        Main_Net,
        Test_Net,
        Dev_Net,
        Local_Net,
        Custom
    }

    public enum EthereumNetwork
    {
        Unknown,
        Main_Net,
        Goerli,
        Local_Net
    }

    public enum BinanceSmartChainNetwork
    {
        Unknown,
        Main_Net,
        Test_Net,
        Local_Net
    }

    public enum UiPreviewDevice
    {
        Auto,
        Pixel_6,
        IPhone_13,
        Galaxy_S20,
        IPad_Mini,
        Tablet_7_Inch,
        Tablet_10_Inch,
        IPhone_6_9,
        IPhone_4_7,
        IPad_13
    }

    public enum PasswordMode
    {
        Ask_Always,
        Ask_Only_On_Login,
        Master_Password
    }

    public static class SettingsExtension
    {
        public static bool IsValidURL(this string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return false;
            }

            if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
            {
                return false;
            }

            // This check used to be the wrong way round. It ran only when TryCreate had failed,
            // where it would have used a null value, so ftp:// and other schemes passed. The wallet
            // only ever talks to http and https endpoints.
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uriResult)
                || (uriResult.Scheme != Uri.UriSchemeHttp && uriResult.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }

            // This fixes common copy-paste issue allowed by checks above.
            // Specifically rejects this: 'https://somesite//rpc'
            if (Regex.Matches(url, "//").Count > 1)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Returns the address of the same JSON-RPC endpoint on its structured route, which is the
        /// one ending in "v2".
        /// </summary>
        /// <remarks>
        /// The node serves the same JSON-RPC handler on `/rpc` and on `/rpc/v2`, and it chooses the
        /// form of the answer from the path alone. The whole difference is that suffix.
        /// On the old path a struct or an array inside a property list arrives as a JSON document
        /// packed into a string. On the structured path it arrives as a real JSON array or object.
        /// The wallet reads only the structured form, so the suffix is always added. An address
        /// that has no structured route then fails openly. The alternative would be to drop the
        /// whole wallet back to the old form without saying so.
        /// The setting the user sees and edits stays the plain address. This conversion happens in
        /// the one place where the API client is built.
        /// </remarks>
        public static string ToStructuredRpcUrl(this string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return url;
            }

            var trimmed = url.TrimEnd('/');
            if (trimmed.EndsWith("/v2", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            return trimmed + "/v2";
        }
    }

    public class Settings
    {
        public const string PhantasmaRPCTag = "settings.phantasma.rpc.url";
        public const string PhantasmaExplorerTag = "settings.phantasma.explorer.url";
        public const string PhantasmaNftExplorerTag = "settings.phantasma.nft.explorer.url.v2";
        public const string PhantasmaPoaUrlTag = "settings.phantasma.poa.url";
        public const string NexusNameTag = "settings.nexus.name";

        public const string NexusKindTag = "settings.nexus.kind";
        public const string CurrencyTag = "settings.currency";

        public const string LogLevelTag = "log.level";
        public const string LogOverwriteModeTag = "log.overwrite.mode";

        public const string UiFramerateTag = "ui.framerate";
        public const string UiScaleMultiplierTag = "ui.scale.multiplier";
        public const string UiPreviewDeviceTag = "ui.preview.device";
        public const string InitialWindowWidthTag = "initial.window.width";
        public const string InitialWindowHeightTag = "initial.window.height";

        public const string TtrsNftSortModeTag = "ttrs.nft.sort.mode";
        public const string NftSortModeTag = "nft.sort.mode";
        public const string NftSortDirectionTag = "nft.sort.direction";

        public const string LastVisitedFolderTag = "last.visited.folder";

        public const string MnemonicPhraseLengthTag = "mnemonic.phrase.length";
        public const string MnemonicPhraseVerificationModeTag = "mnemonic.phrase.verification.mode";

        public const string PasswordModeTag = "password.mode";

        public const string DevModeTag = "developer.mode";
        public const string DevNoValidationModeTag = "developer.no.validation.mode";
        public const string ShowUnstableToolsTag = "unstable.tools.visible";
        public const string LastShownInformationScreenTag = "last.shown.information.screen";
        public const string UseVmTransactionsTag = "use.vm.transactions";
        public const string BalanceDisplayThresholdTag = "balance.display.threshold";
        public const string BalanceDisplayPrecisionTag = "balance.display.precision";
        public const string FeeOfferMarginPercentTag = "fee.offer.margin.percent";
        public const string LogFolderPathTag = "log.folder.path";

        public string phantasmaRPCURL;
        public string phantasmaExplorer;
        public string phantasmaNftExplorer;
        public string phantasmaPoaUrl;
        public string nexusName;
        public string currency;
        public bool settingRequireReconfiguration = false;
        public NexusKind nexusKind;
        public Log.Level logLevel;
        public bool logOverwriteMode;
        public int uiFramerate;
        public float uiScaleMultiplier;
        public UiPreviewDevice uiPreviewDevice;
        public int initialWindowWidth;
        public int initialWindowHeight;
        public int ttrsNftSortMode;
        public int nftSortMode;
        public int nftSortDirection;
        public string lastVisitedFolder;
        public MnemonicPhraseLength mnemonicPhraseLength;
        public PasswordMode passwordMode;
        public bool devMode;
        public bool devMode_NoValidation;
        public bool showUnstableTools;
        public int lastShownInformationScreen;
        public bool useVmTransactions;
        public decimal balanceDisplayThreshold;
        public int balanceDisplayPrecision;

        /// <summary>
        /// Percentage added to the gas and storage ceilings a transaction offers. Zero offers
        /// exactly what the fee plan says.
        /// </summary>
        /// <remarks>
        /// This chain has no fee market. A larger offer buys no speed and no priority, because the
        /// only numbers a sender controls are the two ceilings. It buys one thing: room for the
        /// wallet's own estimate to be wrong on the low side. The unused part of an offer is not
        /// charged, so the margin costs nothing on a transaction that works.
        /// The default is zero on purpose. A hidden pad would cover up defects in the estimate,
        /// which is why the SDK removed the one it used to add.
        /// </remarks>
        public int feeOfferMarginPercent;
        public string logFolderPath;

        public override string ToString()
        {
            return "Nexus kind: " + this.nexusKind.ToString() + "\n" +
                "Phantasma RPC: " + this.phantasmaRPCURL + "\n" +
                "Phantasma Explorer: " + this.phantasmaExplorer + "\n" +
                "Phantasma NFT Explorer: " + this.phantasmaNftExplorer + "\n" +
                "Phantasma POA URL: " + this.phantasmaPoaUrl + "\n" +
                "Nexus name: " + this.nexusName + "\n" +
                "Currency: " + this.currency + "\n" +
                "UI framerate: " + this.uiFramerate + "\n" +
                "UI scale multiplier: " + this.uiScaleMultiplier + "\n" +
                "UI preview device: " + this.uiPreviewDevice + "\n" +
                "Log level: " + this.logLevel + "\n" +
                "Log overwrite: " + this.logOverwriteMode + "\n" +
                "TTRS NFT sort mode: " + this.ttrsNftSortMode + "\n" +
                "NFT sort mode: " + this.nftSortMode + "\n" +
                "NFT sort direction: " + this.nftSortDirection + "\n" +
                "Mnemonic phrase length: " + this.mnemonicPhraseLength + "\n" +
                "Password mode: " + this.passwordMode + "\n" +
                "Developer mode: " + this.devMode + "\n" +
                "Developer mode (no validation): " + this.devMode_NoValidation + "\n" +
                "Show unstable tools: " + this.showUnstableTools + "\n" +
                "Use VM transactions: " + this.useVmTransactions + "\n" +
                "Balance min: " + this.balanceDisplayThreshold + "\n" +
                "Balance precision: " + this.balanceDisplayPrecision + "\n" +
                "Fee offer margin: " + this.feeOfferMarginPercent + "%\n" +
                "Log folder: " + (string.IsNullOrWhiteSpace(this.logFolderPath) ? "<default>" : this.logFolderPath);
        }

        public void LoadLogSettings()
        {
            var logLevel = PlayerPrefs.GetString(LogLevelTag, Log.Level.Networking.ToString());
            if (!Enum.TryParse<Log.Level>(logLevel, true, out this.logLevel))
            {
                this.logLevel = Log.Level.Networking;
            }

            this.logOverwriteMode = PlayerPrefs.GetInt(LogOverwriteModeTag, 1) != 0;
            this.logFolderPath = PlayerPrefs.GetString(LogFolderPathTag, string.Empty);
        }

        public void Load()
        {
            Log.Write("Settings: Loading...");

            // The fee settings the user could tune by hand are gone, because fees are now priced
            // from the gas config of the chain. Installations that had them still keep their last
            // values. The keys are dropped here, so that an export and import, or a future setting
            // with the same name, cannot bring them back.
            PlayerPrefs.DeleteKey("settings.fee.price");
            PlayerPrefs.DeleteKey("settings.fee.limit");
            PlayerPrefs.DeleteKey("scriptless.max.gas");
            PlayerPrefs.DeleteKey("scriptless.max.data");

            var nexusKind = PlayerPrefs.GetString(NexusKindTag, NexusKind.Main_Net.ToString());
            if (!Enum.TryParse<NexusKind>(nexusKind, true, out this.nexusKind))
            {
                Log.Write("Settings: Cannot parse nexus: " + nexusKind);
                this.nexusKind = NexusKind.Unknown;
            }

            this.phantasmaRPCURL = PlayerPrefs.GetString(PhantasmaRPCTag, GetDefaultValue(PhantasmaRPCTag));
            if (this.nexusKind == NexusKind.Main_Net || this.nexusKind == NexusKind.Test_Net || this.nexusKind == NexusKind.Dev_Net)
            {
                // For mainnet/testnet we always load defaults for hidden settings,
                // to avoid dealing with "stuck" values from old PG version that had different defaults.
                this.phantasmaExplorer = GetDefaultValue(PhantasmaExplorerTag);
                this.phantasmaNftExplorer = GetDefaultValue(PhantasmaNftExplorerTag);
                this.phantasmaPoaUrl = GetDefaultValue(PhantasmaPoaUrlTag);
                this.nexusName = GetDefaultValue(NexusNameTag);
            }
            else
            {
                this.phantasmaExplorer = PlayerPrefs.GetString(PhantasmaExplorerTag, GetDefaultValue(PhantasmaExplorerTag));
                this.phantasmaNftExplorer = PlayerPrefs.GetString(PhantasmaNftExplorerTag, GetDefaultValue(PhantasmaNftExplorerTag));
                this.phantasmaPoaUrl = PlayerPrefs.GetString(PhantasmaPoaUrlTag, GetDefaultValue(PhantasmaPoaUrlTag));
                this.nexusName = PlayerPrefs.GetString(NexusNameTag, GetDefaultValue(NexusNameTag));
            }

            this.currency = PlayerPrefs.GetString(CurrencyTag, "USD");
            var defaultBalanceThreshold = 0.001m;
            var balanceThresholdText = PlayerPrefs.GetString(BalanceDisplayThresholdTag, defaultBalanceThreshold.ToString(CultureInfo.InvariantCulture));
            if (!decimal.TryParse(balanceThresholdText, NumberStyles.Number, CultureInfo.InvariantCulture, out balanceDisplayThreshold) || balanceDisplayThreshold < 0)
            {
                balanceDisplayThreshold = defaultBalanceThreshold;
            }

            var defaultBalancePrecision = 4;
            balanceDisplayPrecision = PlayerPrefs.GetInt(BalanceDisplayPrecisionTag, defaultBalancePrecision);
            if (balanceDisplayPrecision < 0 || balanceDisplayPrecision > 18)
            {
                balanceDisplayPrecision = defaultBalancePrecision;
            }

            feeOfferMarginPercent = PlayerPrefs.GetInt(FeeOfferMarginPercentTag, 0);
            if (feeOfferMarginPercent < 0 || feeOfferMarginPercent > 100)
            {
                feeOfferMarginPercent = 0;
            }

            this.uiFramerate = PlayerPrefs.GetInt(UiFramerateTag, -1);
            this.uiScaleMultiplier = PlayerPrefs.GetFloat(UiScaleMultiplierTag, 1f);
            if (this.uiScaleMultiplier <= 0f)
            {
                this.uiScaleMultiplier = 1f;
            }
            var previewDevice = PlayerPrefs.GetString(UiPreviewDeviceTag, UiPreviewDevice.Auto.ToString());
            if (!Enum.TryParse<UiPreviewDevice>(previewDevice, true, out this.uiPreviewDevice))
            {
                this.uiPreviewDevice = UiPreviewDevice.Auto;
            }
            this.initialWindowWidth = PlayerPrefs.GetInt(InitialWindowWidthTag, -1);
            this.initialWindowHeight = PlayerPrefs.GetInt(InitialWindowHeightTag, -1);

            LoadLogSettings();

            this.ttrsNftSortMode = PlayerPrefs.GetInt(TtrsNftSortModeTag, 0);
            this.nftSortMode = PlayerPrefs.GetInt(NftSortModeTag, 0);
            this.nftSortDirection = PlayerPrefs.GetInt(NftSortDirectionTag, 0);

            var documentFolderPath = GetDocumentPath();
            this.lastVisitedFolder = PlayerPrefs.GetString(LastVisitedFolderTag, documentFolderPath);
            if (!System.IO.Directory.Exists(this.lastVisitedFolder))
                this.lastVisitedFolder = documentFolderPath;

            var mnemonicPhraseLength = PlayerPrefs.GetString(MnemonicPhraseLengthTag, MnemonicPhraseLength.Twelve_Words.ToString());
            if (!Enum.TryParse<MnemonicPhraseLength>(mnemonicPhraseLength, true, out this.mnemonicPhraseLength))
            {
                this.mnemonicPhraseLength = MnemonicPhraseLength.Twelve_Words;
            }

            var passwordMode = PlayerPrefs.GetString(PasswordModeTag, PasswordMode.Ask_Always.ToString());
            if (!Enum.TryParse<PasswordMode>(passwordMode, true, out this.passwordMode))
            {
                this.passwordMode = PasswordMode.Ask_Always;
            }

            this.devMode = PlayerPrefs.GetInt(DevModeTag, 0) != 0;
            this.devMode_NoValidation = PlayerPrefs.GetInt(DevNoValidationModeTag, 0) != 0;
            this.showUnstableTools = PlayerPrefs.GetInt(ShowUnstableToolsTag, 0) != 0;

            this.lastShownInformationScreen = PlayerPrefs.GetInt(LastShownInformationScreenTag, 0);

            this.useVmTransactions = PlayerPrefs.GetInt(UseVmTransactionsTag, 0) != 0;

            Log.Write("Settings: Load: " + ToString());
        }

        public string GetDefaultValue(string tag)
        {
            string _return_value = String.Empty;

            switch (tag)
            {
                case PhantasmaRPCTag:
                    switch (nexusKind)
                    {
                        case NexusKind.Main_Net:
                            _return_value = "https://pharpc1.phantasma.info/rpc";
                            break;

                        case NexusKind.Test_Net:
                            _return_value = "https://testnet.phantasma.info/rpc";
                            break;

                        case NexusKind.Dev_Net:
                            _return_value = "https://devnet.phantasma.info/rpc";
                            break;

                        case NexusKind.Local_Net:
                            _return_value = "http://localhost:5172/rpc";
                            break;

                        default:
                            _return_value = "https://pharpc1.phantasma.info/rpc";
                            break;
                    }
                    break;

                case PhantasmaExplorerTag:
                    switch (nexusKind)
                    {
                        case NexusKind.Main_Net:
                            _return_value = "https://explorer.phantasma.info";
                            break;

                        case NexusKind.Test_Net:
                            _return_value = "https://testnet-explorer.phantasma.info/";
                            break;

                        case NexusKind.Dev_Net:
                            _return_value = "https://devnet-explorer.phantasma.info/";
                            break;

                        case NexusKind.Local_Net:
                            _return_value = "http://localhost:3000/";
                            break;

                        default:
                            _return_value = "https://explorer.phantasma.info";
                            break;
                    }
                    break;

                case PhantasmaNftExplorerTag:
                    // No network has a default NFT explorer any more, because the GhostMarket links
                    // were retired. An empty value hides the explorer button on each NFT.
                    break;

                case PhantasmaPoaUrlTag:
                    switch (nexusKind)
                    {
                        case NexusKind.Main_Net:
                            _return_value = "https://poa.phantasma.info";
                            break;

                        default:
                            _return_value = "https://poa.phantasma.info";
                            break;
                    }
                    break;

                case NexusNameTag:
                    switch (nexusKind)
                    {
                        case NexusKind.Main_Net:
                            _return_value = "mainnet";
                            break;

                        case NexusKind.Test_Net:
                        case NexusKind.Dev_Net:
                            _return_value = "testnet";
                            break;

                        default:
                            _return_value = "simnet";
                            break;
                    }
                    break;

                default:
                    return "";
            }

            Log.Write("Settings: GetDefaultValue(" + tag + "->default): " + _return_value, Log.Level.Debug2);
            return _return_value;
        }

        public void Save()
        {
            PlayerPrefs.SetString(NexusKindTag, nexusKind.ToString());
            PlayerPrefs.SetString(PhantasmaRPCTag, this.phantasmaRPCURL);
            PlayerPrefs.SetString(PhantasmaExplorerTag, this.phantasmaExplorer);
            PlayerPrefs.SetString(PhantasmaNftExplorerTag, this.phantasmaNftExplorer);
            PlayerPrefs.SetString(PhantasmaPoaUrlTag, this.phantasmaPoaUrl);

            PlayerPrefs.SetString(NexusNameTag, this.nexusName);
            PlayerPrefs.SetString(CurrencyTag, this.currency);
            PlayerPrefs.SetString(BalanceDisplayThresholdTag, this.balanceDisplayThreshold.ToString(CultureInfo.InvariantCulture));
            PlayerPrefs.SetInt(BalanceDisplayPrecisionTag, this.balanceDisplayPrecision);
            PlayerPrefs.SetInt(FeeOfferMarginPercentTag, this.feeOfferMarginPercent);
            PlayerPrefs.SetInt(UiFramerateTag, this.uiFramerate);
            PlayerPrefs.SetFloat(UiScaleMultiplierTag, this.uiScaleMultiplier);
            PlayerPrefs.SetString(UiPreviewDeviceTag, this.uiPreviewDevice.ToString());
            PlayerPrefs.SetInt(InitialWindowWidthTag, this.initialWindowWidth);
            PlayerPrefs.SetInt(InitialWindowHeightTag, this.initialWindowHeight);
            PlayerPrefs.SetString(LogLevelTag, this.logLevel.ToString());
            PlayerPrefs.SetInt(LogOverwriteModeTag, this.logOverwriteMode ? 1 : 0);
            PlayerPrefs.SetString(LogFolderPathTag, this.logFolderPath ?? string.Empty);
            PlayerPrefs.SetString(MnemonicPhraseLengthTag, this.mnemonicPhraseLength.ToString());
            PlayerPrefs.SetString(PasswordModeTag, this.passwordMode.ToString());
            PlayerPrefs.SetInt(DevModeTag, this.devMode ? 1 : 0);
            PlayerPrefs.SetInt(DevNoValidationModeTag, this.devMode_NoValidation ? 1 : 0);
            PlayerPrefs.SetInt(ShowUnstableToolsTag, this.showUnstableTools ? 1 : 0);

            PlayerPrefs.SetInt(UseVmTransactionsTag, this.useVmTransactions ? 1 : 0);
            PlayerPrefs.Save();

            Log.Write("Settings: Save: " + ToString());
        }

        public void SaveOnExit()
        {
            PlayerPrefs.SetInt(TtrsNftSortModeTag, this.ttrsNftSortMode);
            PlayerPrefs.SetInt(NftSortModeTag, this.nftSortMode);
            PlayerPrefs.SetInt(NftSortDirectionTag, this.nftSortDirection);
            PlayerPrefs.SetString(PhantasmaRPCTag, this.phantasmaRPCURL);
            PlayerPrefs.SetString(BalanceDisplayThresholdTag, this.balanceDisplayThreshold.ToString(CultureInfo.InvariantCulture));
            PlayerPrefs.SetInt(BalanceDisplayPrecisionTag, this.balanceDisplayPrecision);
            PlayerPrefs.SetString(LastVisitedFolderTag, this.lastVisitedFolder);
            PlayerPrefs.SetString(LogFolderPathTag, this.logFolderPath ?? string.Empty);
            PlayerPrefs.SetInt(LastShownInformationScreenTag, this.lastShownInformationScreen);
            PlayerPrefs.Save();

            Log.Write("Settings: Save on exit: TTRS NFT sort mode: " + ttrsNftSortMode + "\n" +
                      "                        NFT sort mode: " + nftSortMode + "\n" +
                      "                        NFT sort direction: " + nftSortDirection + "\n" +
                      "                        Phantasma RPC: " + phantasmaRPCURL + "\n",
                      Log.Level.Debug1);
        }

        public void RestoreEndpoints(bool restoreName)
        {
            this.phantasmaRPCURL = this.GetDefaultValue(PhantasmaRPCTag);
            this.phantasmaExplorer = this.GetDefaultValue(PhantasmaExplorerTag);
            this.phantasmaNftExplorer = this.GetDefaultValue(PhantasmaNftExplorerTag);
            this.phantasmaPoaUrl = this.GetDefaultValue(PhantasmaPoaUrlTag);

            if (restoreName)
            {
                this.nexusName = this.GetDefaultValue(NexusNameTag);
            }

            Log.Write("Settings: Restore endpoints: restoreName mode: " + restoreName + "\n" +
                      "                             Phantasma RPC: " + this.phantasmaRPCURL + "\n" +
                      "                             Phantasma Explorer: " + this.phantasmaExplorer + "\n" +
                      "                             Phantasma NFT Explorer: " + this.phantasmaNftExplorer + "\n" +
                      "                             Phantasma POA URL: " + this.phantasmaPoaUrl + "\n" +
                      "                             Nexus name: " + this.nexusName,
                      Log.Level.Debug1);
        }

        private string GetDocumentPath()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.WindowsPlayer)
                return System.IO.Path.Combine(Environment.ExpandEnvironmentVariables("%userprofile%"), "Documents");
            else if (Application.platform == RuntimePlatform.OSXEditor || Application.platform == RuntimePlatform.OSXPlayer)
                return System.Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) + "/Documents/";
            else if (Application.platform == RuntimePlatform.LinuxPlayer)
                return System.Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            else
            {
                return Application.persistentDataPath;
            }
        }
        // The vSync value the project ships with. It is saved before the first change, so that the
        // value -1 can restore it.
        private static int? defaultVSyncCount;

        /// <summary>
        /// Applies the frame rate from the settings. A positive number turns vSync off and sets that
        /// rate. The value -1 restores what the project ships with.
        /// </summary>
        /// <remarks>
        /// It is called at startup and from the settings screen. A saved rate used to do nothing
        /// until the user typed it in again. Going back to -1 used to take effect only after a
        /// restart.
        /// </remarks>
        public void ApplyUiFramerate()
        {
            defaultVSyncCount ??= QualitySettings.vSyncCount;

            if (uiFramerate > 0)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = uiFramerate;
            }
            else
            {
                QualitySettings.vSyncCount = defaultVSyncCount.Value;
                Application.targetFrameRate = -1;
            }
        }

        public string GetLastVisitedFolder()
        {
            return this.lastVisitedFolder;
        }
        public void SetLastVisitedFolder(string folderPath)
        {
            this.lastVisitedFolder = folderPath;
        }
    }
}
