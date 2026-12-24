using System;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Unity side of the screen-anchored audio renderer. Keeps the user's mode, EQ/dynamics preset,
    /// and optional scene-driven environment reverb override, persists user preferences, and forwards
    /// every change to com.abplayer.xr.SpatialAudio on the Media3 side.
    /// Safe to call before any player exists: the Java class holds state for players created later.
    /// </summary>
    public static class SpatialAudioBridge
    {
        public const int ModeOff = 0;
        public const int ModeSpatial = 1;
        public const int ModeAnchored = 2;

        /// <summary>
        /// Space-matched acoustic profile pushed by immersive environments (e.g. cavern, lakeside,
        /// cloud sea) without altering the user's EQ/dynamics preset.
        /// </summary>
        public readonly struct EnvironmentReverbProfile : IEquatable<EnvironmentReverbProfile>
        {
            public readonly string Name;
            public readonly float RoomDb;
            public readonly float Decay;
            public readonly float DampHz;
            public readonly float Size;

            public EnvironmentReverbProfile(string name, float roomDb, float decay, float dampHz, float size)
            {
                Name = name ?? "";
                RoomDb = Mathf.Clamp(roomDb, -60f, 0f);
                Decay = Mathf.Clamp(decay, 0f, 0.75f);
                DampHz = Mathf.Clamp(dampHz, 800f, 12000f);
                Size = Mathf.Clamp(size, 0.5f, 2.5f);
            }

            public bool Equals(EnvironmentReverbProfile other) =>
                Name == other.Name &&
                Mathf.Approximately(RoomDb, other.RoomDb) &&
                Mathf.Approximately(Decay, other.Decay) &&
                Mathf.Approximately(DampHz, other.DampHz) &&
                Mathf.Approximately(Size, other.Size);

            public override bool Equals(object obj) => obj is EnvironmentReverbProfile other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Name, RoomDb, Decay, DampHz, Size);
        }

        const string ModePrefsKey = "abplayer.spatialAudio.mode";
        const string PresetPrefsKey = "abplayer.spatialAudio.preset";
        const string FollowSceneReverbPrefsKey = "abplayer.spatialAudio.followSceneReverb";
        const string AmbiencePrefsKey = "abplayer.spatialAudio.ambience";
        const string AmbienceLevelPrefsKey = "abplayer.spatialAudio.ambienceLevel";

        public const int AmbienceOff = 0;
        public const int AmbienceLow = 1;
        public const int AmbienceStandard = 2;
        public const int AmbienceHigh = 3;

        // Mirrors SpatialDsp.PRESETS for the editor and desktop, where no Java side exists.
        static readonly string[] FallbackPresetNames = { "Standard", "Cinema", "Dialogue", "Night", "Music" };
        static readonly string[] PresetDisplayNames = { "标准", "影院", "对白", "夜间", "音乐" };
        static readonly float[] AmbienceGains = { 0f, 0.18f, 0.32f, 0.50f };
        static readonly string[] AmbienceLevelNames = { "关", "轻", "标准", "强" };
        static readonly bool android = Application.platform == RuntimePlatform.Android;

        static AndroidJavaClass api;
        static bool apiFailed, loaded, pushed;
        static int mode, preset;
        static bool followSceneReverb = true;
        static int ambienceLevel = AmbienceStandard;
        static EnvironmentReverbProfile? activeEnvironmentReverb;

        public static event Action Changed;

        public static int Mode { get { EnsureLoaded(); return mode; } }
        public static int Preset { get { EnsureLoaded(); return preset; } }
        public static bool FollowSceneReverb { get { EnsureLoaded(); return followSceneReverb; } }
        public static int AmbienceLevel { get { EnsureLoaded(); return ambienceLevel; } }
        public static bool AmbienceEnabled => AmbienceLevel > AmbienceOff;
        public static float AmbienceGain => AmbienceGains[Mathf.Clamp(AmbienceLevel, AmbienceOff, AmbienceHigh)];
        public static string AmbienceLevelDisplayName => AmbienceLevelNames[Mathf.Clamp(AmbienceLevel, AmbienceOff, AmbienceHigh)];
        public static EnvironmentReverbProfile? ActiveEnvironmentReverb => activeEnvironmentReverb;
        public static string CurrentPresetName => PresetName(Preset);
        public static string CurrentPresetDisplayName => PresetDisplayName(Preset);

        public static int PresetCount
        {
            get
            {
                EnsureLoaded();
                return android && EnsureApi() ? CallInt("getPresetCount", FallbackPresetNames.Length) : FallbackPresetNames.Length;
            }
        }

        public static string PresetName(int index)
        {
            EnsureLoaded();
            if (android && EnsureApi())
            {
                try { return api.CallStatic<string>("getPresetName", index); }
                catch (Exception e) { Fail(e); }
            }
            return index >= 0 && index < FallbackPresetNames.Length ? FallbackPresetNames[index] : "";
        }

        public static string PresetDisplayName(int index) =>
            index >= 0 && index < PresetDisplayNames.Length ? PresetDisplayNames[index] : PresetName(index);

        public static string ModeDisplayName(int value) => value switch
        {
            ModeAnchored => "屏幕锚定",
            ModeSpatial => "空间音效",
            _ => "原声透传"
        };

        public static void SetMode(int value)
        {
            EnsureLoaded();
            value = Mathf.Clamp(value, ModeOff, ModeAnchored);
            if (value == mode) return;
            mode = value;
            if (CanPersist())
            {
                PlayerPrefs.SetInt(ModePrefsKey, value);
                PlayerPrefs.Save(); // a force-kill must not lose the user's choice
            }
            Push();
            Changed?.Invoke();
        }

        public static void CycleMode() => SetMode((Mode + 1) % 3);

        public static void SetPreset(int value)
        {
            EnsureLoaded();
            value = Mathf.Clamp(value, 0, PresetCount - 1);
            if (value == preset) return;
            preset = value;
            if (CanPersist())
            {
                PlayerPrefs.SetInt(PresetPrefsKey, value);
                PlayerPrefs.Save();
            }
            Push();
            Changed?.Invoke();
        }

        public static void CyclePreset() => SetPreset((Preset + 1) % PresetCount);

        public static void SetFollowSceneReverb(bool enabled)
        {
            EnsureLoaded();
            if (enabled == followSceneReverb) return;
            followSceneReverb = enabled;
            if (CanPersist())
            {
                PlayerPrefs.SetInt(FollowSceneReverbPrefsKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            PushEnvironmentReverb();
            Changed?.Invoke();
        }

        public static void SetAmbienceLevel(int level)
        {
            EnsureLoaded();
            level = Mathf.Clamp(level, AmbienceOff, AmbienceHigh);
            if (level == ambienceLevel) return;
            ambienceLevel = level;
            if (CanPersist())
            {
                PlayerPrefs.SetInt(AmbienceLevelPrefsKey, level);
                PlayerPrefs.SetInt(AmbiencePrefsKey, level > AmbienceOff ? 1 : 0);
                PlayerPrefs.Save();
            }
            Changed?.Invoke();
        }

        public static void CycleAmbienceLevel() => SetAmbienceLevel((AmbienceLevel + 1) % AmbienceGains.Length);

        public static void SetAmbienceEnabled(bool enabled)
        {
            EnsureLoaded();
            SetAmbienceLevel(enabled ? (ambienceLevel > AmbienceOff ? ambienceLevel : AmbienceStandard) : AmbienceOff);
        }

        /// <summary>Called by immersive scenes to apply a space-matched reverb profile.</summary>
        public static void SetEnvironmentReverb(EnvironmentReverbProfile profile)
        {
            EnsureLoaded();
            if (activeEnvironmentReverb.HasValue && activeEnvironmentReverb.Value.Equals(profile)) return;
            activeEnvironmentReverb = profile;
            PushEnvironmentReverb();
            Changed?.Invoke();
        }

        /// <summary>Called when returning to passthrough or a scene without custom acoustics.</summary>
        public static void ClearEnvironmentReverb()
        {
            EnsureLoaded();
            if (!activeEnvironmentReverb.HasValue) return;
            activeEnvironmentReverb = null;
            PushEnvironmentReverb();
            Changed?.Invoke();
        }

        /// <summary>Pushes persisted mode, preset and active scene acoustics to the native Media3 layer.</summary>
        public static void SyncNative()
        {
            EnsureLoaded();
            Push();
        }

        /// <summary>Estimated AudioTrack + hardware output latency in milliseconds (0 in Editor).</summary>
        public static int GetLatencyMs()
        {
            EnsureLoaded();
            return android && EnsureApi() ? Math.Max(0, CallInt("getLatencyMs", 0)) : 0;
        }

        /// <summary>Directions of the screen centre and edges in the head frame, plus how fast they turn.</summary>
        public static void PushPose(float cx, float cy, float cz, float lx, float ly, float lz,
            float rx, float ry, float rz, float sx, float sy, float sz)
        {
            EnsureLoaded();
            if (!android || !EnsureApi()) return;
            try
            {
                api.CallStatic("setListenerPose", cx, cy, cz, lx, ly, lz, rx, ry, rz, sx, sy, sz);
                if (!pushed) Push();
            }
            catch (Exception e) { Fail(e); }
        }

        static bool CanPersist()
        {
            var net = ABPlayer.PlayerApp.GetNetworkManager();
            return net == null || net.Connections == null || !net.Connections.IsPreview;
        }

        static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            mode = Mathf.Clamp(PlayerPrefs.GetInt(ModePrefsKey, ModeAnchored), ModeOff, ModeAnchored);
            preset = Mathf.Clamp(PlayerPrefs.GetInt(PresetPrefsKey, 0), 0, FallbackPresetNames.Length - 1);
            followSceneReverb = PlayerPrefs.GetInt(FollowSceneReverbPrefsKey, 1) != 0;
            if (PlayerPrefs.HasKey(AmbienceLevelPrefsKey))
                ambienceLevel = Mathf.Clamp(PlayerPrefs.GetInt(AmbienceLevelPrefsKey, AmbienceStandard), AmbienceOff, AmbienceHigh);
            else
                ambienceLevel = PlayerPrefs.GetInt(AmbiencePrefsKey, 1) != 0 ? AmbienceStandard : AmbienceOff;
        }

        static bool EnsureApi()
        {
            if (api != null) return true;
            if (apiFailed) return false;
            try { api = new AndroidJavaClass("com.abplayer.xr.SpatialAudio"); return true; }
            catch (Exception e) { Fail(e); return false; }
        }

        static void Push()
        {
            if (!android || !EnsureApi()) return;
            try
            {
                api.CallStatic("setMode", mode);
                api.CallStatic("setPreset", preset);
                PushEnvironmentReverbCore();
                pushed = true;
            }
            catch (Exception e) { Fail(e); }
        }

        static void PushEnvironmentReverb()
        {
            if (!android || !EnsureApi()) return;
            try { PushEnvironmentReverbCore(); }
            catch (Exception e) { Fail(e); }
        }

        static void PushEnvironmentReverbCore()
        {
            if (followSceneReverb && activeEnvironmentReverb.HasValue)
            {
                var env = activeEnvironmentReverb.Value;
                api.CallStatic("setEnvironmentReverb", env.RoomDb, env.Decay, env.DampHz, env.Size);
            }
            else
            {
                api.CallStatic("clearEnvironmentReverb");
            }
        }

        static int CallInt(string method, int fallback)
        {
            try { return api.CallStatic<int>(method); }
            catch (Exception e) { Fail(e); return fallback; }
        }

        static void Fail(Exception e)
        {
            if (apiFailed) return;
            apiFailed = true;
            Debug.LogWarning("[SpatialAudio] Java bridge unavailable, audio stays unprocessed: " + e.Message);
        }
    }
}
