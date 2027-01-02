using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer.SceneKit
{
    // Only the host constructs voices. An animated empty child marks the onset and position.
    [Serializable]
    public sealed class SceneAudio
    {
        [Serializable] class Settings { public SceneAudio sceneAudio; }
        [Serializable] public sealed class Cue
        {
            public string path, clip;
            public float gain, duringVideo;
            [NonSerialized] internal Transform marker;
            [NonSerialized] internal AudioSource voice;
            [NonSerialized] internal bool high;
        }

        public float ambienceDuringVideo;
        public Cue[] cues;

        static bool Gain(float value) => value >= 0 && value <= 1;

        public static List<string> ExtractClipIds(string json)
        {
            if (string.IsNullOrEmpty(json) || !json.Contains("\"sceneAudio\"")) return null;
            try
            {
                var mix = JsonUtility.FromJson<Settings>(json)?.sceneAudio;
                if (mix?.cues == null || mix.cues.Length == 0 || mix.cues.Length > 12) return null;
                var ids = new List<string>(mix.cues.Length);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var cue in mix.cues)
                {
                    if (cue != null && SceneManifest.IsValidDynamicId(cue.clip) && seen.Add(cue.clip))
                        ids.Add(cue.clip);
                }
                return ids;
            }
            catch
            {
                return null;
            }
        }

        public static SceneAudio Read(GameObject root, string json, Func<string,AudioClip> load)
        {
            if (string.IsNullOrEmpty(json) || !json.Contains("\"sceneAudio\"")) return null;
            var mix = JsonUtility.FromJson<Settings>(json)?.sceneAudio;
            if (mix == null) return null;
            mix.cues ??= Array.Empty<Cue>();
            if (!Gain(mix.ambienceDuringVideo) || mix.cues.Length > 12)
                throw new InvalidDataException("Invalid scene audio mix or more than 12 markers");
            var markers = new HashSet<Transform>();
            var clips = new Dictionary<string,AudioClip>();
            float duration = 0;
            foreach (var cue in mix.cues)
            {
                if (cue == null || !Gain(cue.gain) || !Gain(cue.duringVideo) ||
                    !SceneManifest.IsValidDynamicId(cue.clip) || string.IsNullOrEmpty(cue.path) ||
                    cue.path.Length > 256 || cue.path.StartsWith("/", StringComparison.Ordinal))
                    throw new InvalidDataException("Invalid scene audio cue");
                var marker = root.transform.Find(cue.path);
                if (!marker || !marker.IsChildOf(root.transform) || marker == root.transform ||
                    marker.childCount != 0 || !markers.Add(marker))
                    throw new InvalidDataException("Expected a unique audio marker: " + cue.path);
                cue.marker = marker;
                if (!clips.ContainsKey(cue.clip))
                {
                    var clip = load(cue.clip);
                    if (!clip || clip.channels != 1 || clip.frequency > 48000 || !(clip.length > 0 && clip.length <= 12)
                        || (duration += clip.length) > 48) throw new InvalidDataException("Invalid mono clip: " + cue.clip);
                    clips.Add(cue.clip, clip);
                }
            }
            mix.clips = clips;
            return mix;
        }

        [NonSerialized] Dictionary<string,AudioClip> clips;

        public void Attach(Transform room)
        {
            foreach (var cue in cues)
            {
                // Keep the tail alive when the animation switches the marker back off.
                var go = new GameObject("Voice " + cue.clip);
                go.transform.SetParent(room,false);
                var source = cue.voice = go.AddComponent<AudioSource>();
                source.playOnAwake = false;
                source.clip = clips[cue.clip];
                source.spatialBlend = 1;
                source.dopplerLevel = 0;
                source.minDistance = 1.3f;
                source.maxDistance = 16;
                source.volume = 0;
                cue.high = cue.marker.gameObject.activeInHierarchy;
            }
        }

        public void Tick(float volume, bool video)
        {
            foreach (var cue in cues)
            {
                var source = cue.voice;
                if (!source) continue;
                bool high = cue.marker && cue.marker.gameObject.activeInHierarchy;
                bool fire = high && !cue.high;
                cue.high = high;
                float level = Mathf.Clamp01(volume * cue.gain * (video ? cue.duringVideo : 1));
                if (!(level > 0) || !cue.marker)
                {
                    if (source.isPlaying) source.Stop();
                    source.volume = 0;
                    continue;
                }
                if (!fire && !source.isPlaying) continue;
                source.transform.position = cue.marker.position;
                source.volume = level;
                if (fire && !source.isPlaying) source.Play();
            }
        }
    }
}
