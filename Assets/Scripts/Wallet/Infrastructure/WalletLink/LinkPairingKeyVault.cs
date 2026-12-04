using System;
using System.Text;
using PhantasmaPhoenix.Unity.Core.Logging;
using UnityEngine;

namespace Poltergeist
{
    /// <summary>
    /// Keeps the pairing records of Link v5 sealed at rest (spec §18.3). On an Android player an
    /// AES key in the Android Keystore seals them, and the key never leaves the device. On every
    /// other platform the records are stored as they are, because the wallet has no protected store
    /// there yet.
    /// </summary>
    public static class LinkPairingKeyVault
    {
        /// <summary>A sealed text starts with this, so a plain text is told apart from it.</summary>
        public const string SealedPrefix = "keystore:";

#if UNITY_ANDROID && !UNITY_EDITOR
        // The class in the wallet's Android plugin (AndroidPlugin/.../LinkKeyVault.java).
        private const string VaultClass = "com.phantasma.poltergeistmodule.LinkKeyVault";
#endif

        /// <summary>Returns the text to store for the records, or null when the records cannot be
        /// sealed here although they must be.</summary>
        public static string Protect(string json)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var vault = new AndroidJavaClass(VaultClass))
                {
                    var plain = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
                    return SealedPrefix + vault.CallStatic<string>("encrypt", plain);
                }
            }
            catch (Exception e)
            {
                Log.WriteWarning($"Link pairing records could not be sealed: {e.Message}");
                return null;
            }
#else
            return json;
#endif
        }

        /// <summary>
        /// Returns the records of a stored text, or null when the text cannot be read here: a
        /// sealed text on a platform without the Keystore, a plain text on a platform that seals,
        /// or a sealed text this device's key does not open. The dApps then pair again.
        /// </summary>
        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored))
            {
                return null;
            }

            var sealedText = stored.StartsWith(SealedPrefix, StringComparison.Ordinal);
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!sealedText)
            {
                return null;
            }

            try
            {
                using (var vault = new AndroidJavaClass(VaultClass))
                {
                    var plain = vault.CallStatic<string>("decrypt", stored.Substring(SealedPrefix.Length));
                    return Encoding.UTF8.GetString(Convert.FromBase64String(plain));
                }
            }
            catch (Exception e)
            {
                // The key was renewed or the data was changed. The records are lost.
                Log.WriteWarning($"Link pairing records could not be unsealed: {e.Message}");
                return null;
            }
#else
            return sealedText ? null : stored;
#endif
        }
    }
}
