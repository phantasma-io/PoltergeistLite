using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using PhantasmaPhoenix.Protocol;
using UnityEngine;

namespace Poltergeist
{
    /// <summary>
    /// Durable Phantasma Link v5 pairing storage (spec §15/§17) over PlayerPrefs, so paired
    /// dApps keep their deeplink channel across wallet restarts. Same model as
    /// <see cref="PlayerPrefsLinkSessionStore"/>: all calls arrive on the Unity main thread, and
    /// the store keeps every record it is given. A pairing ends with its session (spec §18.3),
    /// and the dispatcher bounds the sessions. The records hold the pairing keys, so they are
    /// sealed at rest through <see cref="LinkPairingKeyVault"/>.
    /// </summary>
    public sealed class PlayerPrefsLinkPairingStore : ILinkPairingStore
    {
        private Dictionary<string, LinkPairingRecord> _records;

        private Dictionary<string, LinkPairingRecord> Records
        {
            get
            {
                if (_records == null)
                {
                    _records = Load();
                }
                return _records;
            }
        }

        public LinkPairingRecord Get(string topic)
        {
            return Records.TryGetValue(topic, out var record) ? record : null;
        }

        public void Save(LinkPairingRecord record)
        {
            Records[record.Topic] = record;
            Persist();
        }

        public void Remove(string topic)
        {
            if (Records.Remove(topic))
            {
                Persist();
            }
        }

        public LinkPairingRecord[] List()
        {
            return Records.Values.ToArray();
        }

        private static Dictionary<string, LinkPairingRecord> Load()
        {
            PlayerPrefsLinkStorage.ClearRecordsOfOlderVersions();
            try
            {
                var json = LinkPairingKeyVault.Unprotect(PlayerPrefs.GetString(PlayerPrefsLinkStorage.PairingsKey, ""));
                if (!string.IsNullOrEmpty(json))
                {
                    var records = JsonConvert.DeserializeObject<List<LinkPairingRecord>>(json);
                    if (records != null)
                    {
                        return records
                            .Where(r => !string.IsNullOrEmpty(r.Topic) && r.Key != null && r.Key.Length == 32)
                            .ToDictionary(r => r.Topic);
                    }
                }
            }
            catch (Exception)
            {
                // A corrupt blob must not break the wallet; dApps simply re-pair.
            }
            return new Dictionary<string, LinkPairingRecord>();
        }

        private void Persist()
        {
            var sealedText = LinkPairingKeyVault.Protect(JsonConvert.SerializeObject(Records.Values.ToArray()));
            if (sealedText == null)
            {
                // The records must not lie in plain preferences. They stay in memory for this run,
                // and the stored text, if any, stays as it was.
                return;
            }

            PlayerPrefs.SetString(PlayerPrefsLinkStorage.PairingsKey, sealedText);
            PlayerPrefs.Save();
        }
    }
}
