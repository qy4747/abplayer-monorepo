using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    internal sealed class ComicFavoriteStore
    {
        readonly bool temporary;
        readonly string prefsKey;
        List<ComicFavoriteEntry> entries;

        public int Count => entries.Count;
        public IReadOnlyList<ComicFavoriteEntry> Entries => entries;

        public ComicFavoriteStore(bool temporary, string prefsKey = ComicFavoriteRules.PrefsKey)
        {
            this.temporary = temporary;
            this.prefsKey = prefsKey;
            if (temporary || !PlayerPrefs.HasKey(prefsKey))
            {
                entries = new List<ComicFavoriteEntry>();
                return;
            }
            entries = ComicFavoriteRules.Deserialize(PlayerPrefs.GetString(prefsKey, ""));
        }

        public bool Contains(string canonicalKey) =>
            ComicFavoriteRules.Contains(entries, canonicalKey);

        public bool Contains(ComicFavoriteEntry candidate)
        {
            if (candidate == null) return false;
            string key = string.IsNullOrEmpty(candidate.Key) ? ComicFavoriteRules.BuildCanonicalKey(candidate) : candidate.Key;
            return ComicFavoriteRules.Contains(entries, key);
        }

        public ComicFavoriteEntry FindByKey(string canonicalKey)
        {
            if (string.IsNullOrEmpty(canonicalKey)) return null;
            for (int i = 0; i < entries.Count; i++)
                if (string.Equals(entries[i].Key, canonicalKey, StringComparison.Ordinal))
                    return entries[i];
            return null;
        }

        public bool Toggle(ComicFavoriteEntry candidate, out bool added)
        {
            if (!ComicFavoriteRules.Toggle(
                    entries,
                    candidate,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    out var updated,
                    out added))
            {
                return false;
            }
            entries = updated;
            Save();
            return true;
        }

        public bool Remove(string canonicalKey)
        {
            if (string.IsNullOrEmpty(canonicalKey) || !Contains(canonicalKey))
                return false;
            entries = ComicFavoriteRules.Remove(entries, canonicalKey);
            Save();
            return true;
        }

        public bool RefreshMetadataIfSaved(ComicFavoriteEntry refreshed)
        {
            if (!ComicFavoriteRules.UpsertMetadataIfSaved(entries, refreshed, out var updated))
                return false;
            entries = updated;
            Save();
            return true;
        }

        void Save()
        {
            if (temporary) return;
            string serialized = ComicFavoriteRules.Serialize(entries);
            if (string.IsNullOrEmpty(serialized))
                PlayerPrefs.DeleteKey(prefsKey);
            else
                PlayerPrefs.SetString(prefsKey, serialized);
            PlayerPrefs.Save();
        }
    }
}
