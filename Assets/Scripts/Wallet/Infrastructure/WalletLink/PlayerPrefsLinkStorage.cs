using UnityEngine;

namespace Poltergeist
{
    /// <summary>
    /// The PlayerPrefs keys of the Link v5 stores, and the one-time clear of the records that a
    /// wallet before Link 0.4.0 wrote. Both stores call <see cref="ClearRecordsOfOlderVersions"/>
    /// before they read their records.
    /// </summary>
    public static class PlayerPrefsLinkStorage
    {
        public const string SessionsKey = "phantasma.link.v5.sessions";
        public const string PairingsKey = "phantasma.link.v5.pairings";
        public const string VersionKey = "phantasma.link.v5.store.version";

        // 2: the records of Link 0.4.0 (spec 1.2). 3: the pairing records sealed at rest on
        // Android. A wallet before Link 0.4.0 wrote no version key, so its records read as version 0.
        public const int CurrentVersion = 3;

        /// <summary>
        /// Deletes both stores when a wallet before Link 0.4.0 wrote them, and stamps the current
        /// version, so this runs once per installation. A session of that time carries no origin
        /// and no transport, so the dispatcher would serve it to any loopback caller (spec §7). The
        /// relay topics changed with Link 0.4.0, so no dapp reaches a pairing of that time, and
        /// spec §18.3 wants the key of an ended pairing deleted.
        /// </summary>
        public static void ClearRecordsOfOlderVersions()
        {
            if (PlayerPrefs.GetInt(VersionKey, 0) >= CurrentVersion)
            {
                return;
            }

            PlayerPrefs.DeleteKey(SessionsKey);
            PlayerPrefs.DeleteKey(PairingsKey);
            PlayerPrefs.SetInt(VersionKey, CurrentVersion);
            PlayerPrefs.Save();
        }
    }
}
