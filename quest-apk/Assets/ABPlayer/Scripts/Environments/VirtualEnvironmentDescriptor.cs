using System;
using UnityEngine;
using UnityEngine.Serialization;

namespace ABPlayer
{
    public enum EnvironmentContentSource { BuiltIn, AssetBundle }

    [CreateAssetMenu(fileName = "VirtualEnvironmentDescriptor", menuName = "ABPlayer/Environments/Environment Descriptor")]
    public sealed class VirtualEnvironmentDescriptor : ScriptableObject
    {
        public const string PassthroughId = "passthrough";

        [Header("Identity")]
        public string id = PassthroughId;
        public string displayName = "透视空间";
        public string subtitle = "真实房间与 MR 染光";
        public bool isPassthrough;
        // A windowed environment has a prefab and a live passthrough background.
        public bool usesRoomWindows;
        public int sortOrder;

        [Header("Visuals & Transition")]
        public Color accentColor = new Color(0.86f, 0.90f, 0.98f, 1f);
        public Color transitionVeilColor = new Color(0.05f, 0.07f, 0.11f, 1f);
        public Sprite thumbnail;

        [Header("Runtime Loading")]
        public EnvironmentContentSource contentSource;
        [FormerlySerializedAs("resourcesPrefabPath")] public string contentKey = "";
        public string resourcesPrefabPath { get => contentKey; set => contentKey = value; }
        public bool IsExternal => contentSource == EnvironmentContentSource.AssetBundle;
        [NonSerialized] public SceneKit.SceneManifest Creator;
        public SceneKit.CommentPlacement commentPlacement;
        public SceneKit.CommentPlacement Comments => Creator?.comments ?? (id switch
        {
            "starsea" => SceneKit.CommentPlacement.ProjectedWings,
            "ink-frame" => SceneKit.CommentPlacement.Comic,
            _ => commentPlacement
        });

        public void SetContent(string key, EnvironmentContentSource source = EnvironmentContentSource.BuiltIn)
        {
            contentKey = key;
            contentSource = source;
        }

        [Header("Film Atmosphere Linkage")]
        public bool supportsFilmLink = true;
        public bool requiresFilmMirrorTexture;
        public Vector2Int filmMirrorSize = new Vector2Int(256, 144);
        public bool usesAmbientFilmTint;

        [Header("Fixed Screen Geometry")]
        [Tooltip("Fixed concave screen cylinder radius in metres (0 = flat screen).")]
        public float fixedScreenCurveRadius;
        [Tooltip("Max free-screen distance in metres when unlocked inside this venue (0 = default 3.0m).")]
        public float freeScreenMaxDistance;

        public float EffectiveFixedScreenCurveRadius =>
            Creator != null && Creator.screenCurveRadius > 0f ? Creator.screenCurveRadius : fixedScreenCurveRadius;
        public float EffectiveFreeScreenMaxDistance =>
            Creator != null && Creator.freeScreenMaxDistance > 0f ? Creator.freeScreenMaxDistance : freeScreenMaxDistance;

        [Header("Rendering")]
        [Tooltip("Per-scene Fixed Foveated Rendering (FFR) policy (Default = host default).")]
        public SceneKit.SceneFoveation foveation;

        public SceneKit.SceneFoveation EffectiveFoveation =>
            Creator != null
                ? SceneFoveationRules.Sanitize(Creator.foveation)
                : SceneFoveationRules.Sanitize(foveation);

        [Header("Frosted Glass Capture")]
        [Range(0.25f, 2.5f)] public float glassExposure = 1.0f;

        [Header("Ambience")]
        public AudioClip ambienceLoop;

        [Header("Spatial Audio Reverb")]
        public bool hasReverb;
        public string reverbName = "";
        public float reverbRoomDb = -14f;
        public float reverbDecay = 1.2f;
        public float reverbDampHz = 5500f;
        public float reverbSize = 1.0f;

        public bool TryGetReverbProfile(out SpatialAudioBridge.EnvironmentReverbProfile profile)
        {
            if (!hasReverb || isPassthrough)
            {
                profile = default;
                return false;
            }
            profile = new SpatialAudioBridge.EnvironmentReverbProfile(
                string.IsNullOrEmpty(reverbName) ? displayName : reverbName,
                reverbRoomDb,
                reverbDecay,
                reverbDampHz,
                reverbSize);
            return true;
        }

        public static VirtualEnvironmentDescriptor CreateRuntimePassthroughFallback()
        {
            var desc = CreateInstance<VirtualEnvironmentDescriptor>();
            desc.hideFlags = HideFlags.DontSave;
            desc.id = PassthroughId;
            desc.displayName = "透视空间";
            desc.subtitle = "真实房间 · MR 沉浸染光";
            desc.isPassthrough = true;
            desc.sortOrder = 0;
            desc.accentColor = new Color(0.86f, 0.91f, 0.99f, 1f);
            desc.transitionVeilColor = new Color(0.05f, 0.07f, 0.11f, 1f);
            desc.supportsFilmLink = false;
            desc.hasReverb = false;
            return desc;
        }
    }
}
