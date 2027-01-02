using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    public struct EnvironmentFilmFrame
    {
        public bool HasVideo;
        internal Texture2D PhotoSource;
        internal RenderTexture UnfilteredVideo;
        internal bool HasLinkedImage => FilmLinkEnabled && (HasVideo || PhotoSource);
        public bool FilmLinkEnabled;
        public RenderTexture FilmMirrorTexture;
        public int FilmMirrorWidth;
        public float FilmMirrorAverageLod;
        public Transform ScreenTransform;
        public Vector3 ScreenCenter;
        public Vector3 ScreenRightHalf;
        public Vector3 ScreenUpHalf;
        public Color AmbientColor;
        public float Luminance;
        public float EnvironmentBrightness;
        public float ArrivalProgress;
        public bool ImmersiveRelightEnabled;
        public float ImmersiveRelightBlend;

#if ABPLAYER_PICO || UNITY_EDITOR
        internal bool UsePlaybackLighting;
        internal float PlaybackBlend;

        internal static float CatalogEnvironmentBrightness(VirtualEnvironmentDescriptor scene, float browsingLight)
        {
            float browsing = Mathf.Clamp(browsingLight, Relighted.MIN_BROWSING_LIGHT, 1f);
            string id = scene ? scene.id : null;
            if (scene == null || scene.Creator != null || id == "ktv")
            {
                float native = id switch
                {
                    "user-baiyujing" or "user-meridian" or "user-spring-reel-v3" => .64f,
                    "user-trillium-dawn" or "user-trillium-night" => BrightnessController.DEFAULT_BRIGHTNESS,
                    _ => 1f
                };
                return native * browsing;
            }
            return id switch
            {
                "cloud-sea" => Mathf.InverseLerp(.18f, 1.15f, browsing),
                "mist-meadow" or "mist-meadow-wheat" => Mathf.InverseLerp(.18f, 1.08f, browsing),
                "obsidian-lake" => Mathf.InverseLerp(.26f, 1.40f, browsing),
                "crystal-grotto" => Mathf.InverseLerp(.27f, 1.40f, browsing),
                _ => BrightnessController.DEFAULT_BRIGHTNESS * browsing
            };
        }

        // Browsing uses its own environment light setting (defaulting to 100% native scene colors),
        // fully decoupled from the video playback brightness slider.
        internal void ApplyPlaybackLighting(float progress, VirtualEnvironmentDescriptor scene = null, float browsingLight = -1f)
        {
            UsePlaybackLighting = true;
            PlaybackBlend = Mathf.Clamp01(progress);
            float browsing = browsingLight >= 0f ? browsingLight : Relighted.GetBrowsingEnvironmentLight();
            float catalogBrightness = CatalogEnvironmentBrightness(scene, browsing);
            EnvironmentBrightness = Mathf.Lerp(catalogBrightness, .76f * Mathf.Clamp01(EnvironmentBrightness), PlaybackBlend);
            ImmersiveRelightBlend *= PlaybackBlend;
            ImmersiveRelightEnabled &= PlaybackBlend > 0f;
        }
#endif

        // Immersion leaves less steady light even at the top of the slider.
        // At the bottom, preserve the near-black room and independent emitter.
        internal float HouseDimming
        {
            get
            {
#if ABPLAYER_PICO
                float dark = 1f - Mathf.Clamp01(EnvironmentBrightness);
                float square = dark * dark;
                float blend = Mathf.Clamp01(ImmersiveRelightBlend);
                if (UsePlaybackLighting)
                    return .08f * PlaybackBlend + blend * (.19f + .73f * square * square);
                return blend * square * square;
#else
                return ImmersiveRelightBlend;
#endif
            }
        }
    }

    public readonly struct EnvironmentEnterContext
    {
        public readonly VirtualEnvironmentDescriptor Descriptor;
        public readonly Transform EnvironmentRoot;
        public readonly VirtualEnvironmentManager Manager;
        public readonly VenueTuning Tuning;

        public EnvironmentEnterContext(
            VirtualEnvironmentDescriptor descriptor,
            Transform environmentRoot,
            VirtualEnvironmentManager manager,
            VenueTuning tuning = null)
        {
            Descriptor = descriptor;
            EnvironmentRoot = environmentRoot;
            Manager = manager;
            Tuning = tuning;
        }
    }

    /// <summary>
    /// Base adapter component attached to a virtual environment prefab root.
    /// Implementors translate uniform EnvironmentFilmFrame updates into environment-specific
    /// shader globals or controller calls without coupling player systems to individual scenes.
    /// </summary>
    public abstract class VirtualEnvironmentAdapter : MonoBehaviour
    {
        public const int MaxSafeEnvironmentRenderQueue = 2750;
        public const int MinNormalizedTransparentQueue = 2600;
        public const int ForbiddenQueueThreshold = 2850;
        public AudioClip bundledAmbience;

        readonly List<Material> ownedQueueClones = new List<Material>();

        /// <summary>
        /// Optional minimum camera eye height (meters above environment floor) so seated or
        /// reclined users stay comfortably above tall ground cover such as meadow/wheat blades.
        /// Standing users taller than this value keep their true physical floor.
        /// </summary>
        public virtual float MinimumEyeHeight => 0f;

        public virtual void OnEnvironmentEnter(in EnvironmentEnterContext context) { }
        // While the outgoing view still fully covers the destination, returning
        // false defers both the reveal and the first glass capture by one frame.
        internal virtual bool PrepareReveal() => true;
        public virtual void OnEnvironmentFrame(in EnvironmentFilmFrame frame) { }
        public virtual void OnFilmLinkChanged(bool enabled) { }
        public virtual void OnEnvironmentPausedForPano(bool paused) { }
        public virtual void OnEnvironmentExit() { }

        /// <summary>
        /// Ensures every transparent/additive atmospheric shader in the environment stays
        /// strictly below the transition dome (2860), screen hole punch (2880), 3D screen (2900),
        /// and all UI/danmaku (>=3000), while preserving relative draw order among environment passes.
        /// </summary>
        internal void NormalizeRenderQueuesAndLayers(int targetLayer)
        {
            SetLayerRecursively(gameObject, targetLayer);

            var renderers = GetComponentsInChildren<Renderer>(true);
            var sharedToClone = new Dictionary<Material, Material>();
            int minOver = int.MaxValue;
            int maxOver = int.MinValue;

            for (int r = 0; r < renderers.Length; r++)
            {
                var mats = renderers[r].sharedMaterials;
                if (mats == null) continue;
                for (int m = 0; m < mats.Length; m++)
                {
                    var mat = mats[m];
                    if (!mat) continue;
                    int q = mat.renderQueue;
                    if (q >= ForbiddenQueueThreshold)
                    {
                        if (q < minOver) minOver = q;
                        if (q > maxOver) maxOver = q;
                    }
                }
            }

            if (minOver == int.MaxValue) return;
            int span = Mathf.Max(1, maxOver - minOver);
            int targetSpan = MaxSafeEnvironmentRenderQueue - MinNormalizedTransparentQueue;

            for (int r = 0; r < renderers.Length; r++)
            {
                var renderer = renderers[r];
                var mats = renderer.sharedMaterials;
                if (mats == null || mats.Length == 0) continue;
                bool changed = false;
                for (int m = 0; m < mats.Length; m++)
                {
                    var mat = mats[m];
                    if (!mat || mat.renderQueue < ForbiddenQueueThreshold) continue;
                    if (!sharedToClone.TryGetValue(mat, out var clone))
                    {
                        clone = new Material(mat) { hideFlags = HideFlags.DontSave };
                        int offset = mat.renderQueue - minOver;
                        int mapped = MinNormalizedTransparentQueue +
                            Mathf.RoundToInt((float)offset / span * Mathf.Min(span, targetSpan));
                        clone.renderQueue = Mathf.Clamp(mapped, MinNormalizedTransparentQueue, MaxSafeEnvironmentRenderQueue);
                        sharedToClone[mat] = clone;
                        ownedQueueClones.Add(clone);
                    }
                    mats[m] = clone;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = mats;
            }
        }

        public static void SetLayerRecursively(GameObject root, int layer)
        {
            if (!root) return;
            var transforms = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
                transforms[i].gameObject.layer = layer;
        }

        protected virtual void OnDestroy()
        {
            for (int i = 0; i < ownedQueueClones.Count; i++)
            {
                var mat = ownedQueueClones[i];
                if (!mat) continue;
                if (Application.isPlaying) Destroy(mat);
                else DestroyImmediate(mat);
            }
            ownedQueueClones.Clear();
        }
    }
}
