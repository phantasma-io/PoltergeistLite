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
    public partial class AccountManager
    {
        // An untouched copy of stored wallet data that could not be read. It is kept so that a
        // later save cannot destroy the only record left of the user's wallets. See Start().
        public const string WalletBackupTag = "wallet.list.backup";

        // Start is called before the first frame update
        void Start()
        {
            Settings.Load();
            // The stored uiFramerate used to take effect only when the user saved the settings
            // screen again. A saved value did nothing after a normal restart.
            Settings.ApplyUiFramerate();

            if (AccountManager.Instance.Settings.initialWindowWidth > 0 && AccountManager.Instance.Settings.initialWindowHeight > 0)
            {
                Screen.SetResolution(AccountManager.Instance.Settings.initialWindowWidth, AccountManager.Instance.Settings.initialWindowHeight, false);
            }

            UpdateRPCURL();

            LoadNexus();

            // Version 1 - original account version used in PG up to version 1.9.
            // Version 2 - new account version.
            // var walletVersion = PlayerPrefs.GetInt(WalletVersionTag, 1);

            var wallets = PlayerPrefs.GetString(WalletTag, "");
            Accounts = new List<Account>();

            if (!string.IsNullOrEmpty(wallets))
            {
                try
                {
                    var bytes = Base16.Decode(wallets);
                    List<Account> accountsTemp = new List<Account>();
                    var reader = new BinaryReader(new MemoryStream(bytes));
                    var size = reader.ReadVarInt();
                    for (int i = 0; i < (int)size; i++)
                    {
                        var account = new Account();
                        account.UnserializeData(reader);
                        accountsTemp.Add(account);
                    }

                    Accounts = accountsTemp; //  = Serialization.Unserialize<Account[]>(bytes).ToList();
                }
                catch (Exception e)
                {
                    Log.WriteFatalError("Error deserializing accounts: " + e);
                    // The stored data is still whole in PlayerPrefs at this moment. The wallet,
                    // however, starts with an empty list, and the next SaveAccounts would write
                    // that empty list over it. Every stored wallet would be gone, with no message.
                    // The untouched data is therefore copied to a second key, where it can still be
                    // recovered, and the user is told instead of being left in the dark.
                    PlayerPrefs.SetString(WalletBackupTag, wallets);
                    PlayerPrefs.Save();
                    WalletApplicationContext.Instance.Messages.Push(
                        "The stored wallet list could not be read and appears damaged.\n\n" +
                        "A backup copy of the raw data was preserved on this device. Do NOT create or import new wallets before contacting support, and make sure you have your seed phrases or private keys backed up.",
                        "Wallet storage problem", MessageKind.Error);
                }
            }

            AccountsAreReadyToBeUsed = true;
            LoadHiddenWallets();

            if (Settings.lastShownInformationScreen == 0)
            {
                Settings.lastShownInformationScreen = 1;

                WalletApplicationContext.Instance.Messages.Push(@"A note for existing Poltergeist wallet users!

If you already have a previous (older, not 'Light') version of Poltergeist installed on your device, then you will need to:

1. Open your previous version of Poltergeist
2. Export your wallets onto your clipboard:
  * Press 'Manage' button available on main screen
  * Press 'Export' button and enter password to encrypt exported accounts, press 'Confirm'
3. Close old app
4. Open the new version of Poltergeist Lite
5. Import wallets data:
  * Press 'Manage' on main screen and then press 'Import'. Paste exported accounts from clipboard and press 'Confirm'. You will need to enter password which you used in the previous step. You will be presented with a list of accounts being imported, press 'Confirm'

Happy Poltergeisting!

Regards,
The Phoenix team", "Notice");
            }
        }

        public void SaveAccounts()
        {
            PlayerPrefs.SetInt(WalletVersionTag, 3);
            MemoryStream stream = new MemoryStream();
            BinaryWriter writer = new BinaryWriter(stream);
            // Account is a struct, so List.ForEach hands the lambda a copy. Writing the version
            // there was lost, and an account the user never opened kept being stored in the old
            // version 2 form, without the N3 address and the version fields.
            // The version is therefore written back through the indexer, so every stored account
            // uses the version 3 form. The reader accepts both forms.
            for (var i = 0; i < Accounts.Count; i++)
            {
                var account = Accounts[i];
                account.version = 3;
                Accounts[i] = account;
            }

            writer.WriteVarInt(Accounts.Count);
            foreach (var account in Accounts)
            {
                account.SerializeData(writer);
            }

            var bytes = stream.ToArray();//Serialization.Serialize(Accounts.ToArray());
            PlayerPrefs.SetString(WalletTag, Base16.Encode(bytes));
            PruneHiddenWallets();
            SaveHiddenWalletsInternal(false);
            PlayerPrefs.Save();
        }

    }
}
