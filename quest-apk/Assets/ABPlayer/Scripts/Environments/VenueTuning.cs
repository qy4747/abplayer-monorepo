using System;
using System.IO;
using ABPlayer.SceneKit;
using Newtonsoft.Json;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Externalizable per-venue layout and danmaku tuning loaded in layers:
    /// 1) Built-in defaults (exact legacy behavior when absent)
    /// 2) Optional TextAsset named "tuning" packed inside the .abscene AssetBundle
    /// 3) Optional loose sidecar file (&lt;id&gt;.tuning.json) in ABPlayerScenes/ (or Creators/)
    ///    which hot-reloads on Quest without rebuilding the APK or .abscene bundle.
    /// </summary>
    [Serializable]
    public sealed class VenueTuning
    {
        public const string SidecarSuffix = ".tuning.json";
        public const int MaxJsonBytes = 32768;

        public static readonly VenueTuning Identity = new();

        [Serializable]
        public sealed class Vec3
        {
            public float x;
            public float y;
            public float z;

            public Vec3() { }
            public Vec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }

            public Vector3 ToVector3() => new(Sanitize(x), Sanitize(y), Sanitize(z));

            public Vec3 Clone() => new(x, y, z);

            public void Clamp(float maxX, float maxY, float maxZ)
            {
                x = Mathf.Clamp(Sanitize(x), -maxX, maxX);
                y = Mathf.Clamp(Sanitize(y), -maxY, maxY);
                z = Mathf.Clamp(Sanitize(z), -maxZ, maxZ);
            }
        }

        [Serializable]
        public sealed class ComicTuning
        {
            public bool belowScreen = true;
            public float zPull = 0.85f;
            public float topY = -1.62f;
            public float slotOffsetX = 1.02f;
            public float staggerY = 0.05f;
            public float belowBand = 1.72f;
            public float belowCantDeg = 5f;
            public float pitchDeg = 7f;
            public float inset = InkFrame.Inset;
            public float band = InkFrame.Band;
            public float row = InkFrame.Row;
            public float enterOutset = 0.12f;
            public float leftY = 0.19f;
            public float rightY = -0.42f;
            public float cantDeg = 10f;
            public float fontScale = 1.12f;
            public Vec3 donOffset = new();
            public float donScale = 1f;
            public Vec3 goOffset = new();
            public float goScale = 1f;

            public ComicTuning Clone() => new()
            {
                belowScreen = belowScreen,
                zPull = zPull,
                topY = topY,
                slotOffsetX = slotOffsetX,
                staggerY = staggerY,
                belowBand = belowBand,
                belowCantDeg = belowCantDeg,
                pitchDeg = pitchDeg,
                inset = inset,
                band = band,
                row = row,
                enterOutset = enterOutset,
                leftY = leftY,
                rightY = rightY,
                cantDeg = cantDeg,
                fontScale = fontScale,
                donOffset = (donOffset ?? new Vec3()).Clone(),
                donScale = donScale,
                goOffset = (goOffset ?? new Vec3()).Clone(),
                goScale = goScale
            };

            public void SanitizeAndClamp()
            {
                zPull = Mathf.Clamp(Sanitize(zPull, 0.85f), 0f, 3.0f);
                topY = Mathf.Clamp(Sanitize(topY, -1.62f), -3.5f, 1.0f);
                slotOffsetX = Mathf.Clamp(Sanitize(slotOffsetX, 1.02f), 0.35f, 4.0f);
                staggerY = Mathf.Clamp(Sanitize(staggerY, 0.05f), -0.8f, 0.8f);
                belowBand = Mathf.Clamp(Sanitize(belowBand, 1.72f), 0.6f, 3.2f);
                belowCantDeg = Mathf.Clamp(Sanitize(belowCantDeg, 5f), -10f, 45f);
                pitchDeg = Mathf.Clamp(Sanitize(pitchDeg, 7f), -10f, 35f);
                inset = Mathf.Clamp(Sanitize(inset, InkFrame.Inset), 0.4f, 12f);
                band = Mathf.Clamp(Sanitize(band, InkFrame.Band), 0.35f, 4f);
                row = Mathf.Clamp(Sanitize(row, InkFrame.Row), 0.05f, 0.5f);
                enterOutset = Mathf.Clamp(Sanitize(enterOutset, 0.12f), -0.5f, 0.8f);
                leftY = Mathf.Clamp(Sanitize(leftY, 0.19f), -2.5f, 2.5f);
                rightY = Mathf.Clamp(Sanitize(rightY, -0.42f), -2.5f, 2.5f);
                cantDeg = Mathf.Clamp(Sanitize(cantDeg, 10f), -20f, 55f);
                fontScale = Mathf.Clamp(Sanitize(fontScale, 1.12f), 0.4f, 2.2f);
                donOffset ??= new Vec3();
                donOffset.Clamp(4f, 4f, 4f);
                donScale = Mathf.Clamp(Sanitize(donScale, 1f), 0.2f, 2.5f);
                goOffset ??= new Vec3();
                goOffset.Clamp(4f, 4f, 4f);
                goScale = Mathf.Clamp(Sanitize(goScale, 1f), 0.2f, 2.5f);
            }
        }

        [Serializable]
        public sealed class AudienceTuning
        {
            public Vec3 originOffset = new();
            public float bottomY = 0.205f;
            public float maxTopY = 0.78f;
            public float tailMinY = 0.064f;
            public float tailDrop = 0.155f;
            public float pitch = AudienceHall.Pitch;
            public float boxWidth = 0f; // <= 0 derives from pitch * 2 - 0.086
            public float lateralScale = 1f; // < 1 pulls bubble boxes inward while tail still aims at seat
            public float fontBase = 0.056f;
            public float fontSlope = 0.082f;
            public float fontMin = 0.097f;
            public float fontMax = 0.14f;
            public float faceViewer = 0f; // 0 = parallel to screen, 1 = full yaw toward viewer eye
            public float tiltDeg = 0f; // upward pitch toward viewer eye
            public float fillBrightness = 0.008f; // 0..1 sRGB dark charcoal fill
            public float fillAlpha = 1f; // multiplier on cue.Alpha for card opacity
            public float rimAlpha = 0.55f;
            public float rimWidth = 0.006f;
            public float textWhiteMix = 0.56f;

            public float EffectiveBoxWidth => boxWidth > 0.2f ? boxWidth : Mathf.Max(0.45f, pitch * 2f - 0.086f);

            public AudienceTuning Clone() => new()
            {
                originOffset = (originOffset ?? new Vec3()).Clone(),
                bottomY = bottomY,
                maxTopY = maxTopY,
                tailMinY = tailMinY,
                tailDrop = tailDrop,
                pitch = pitch,
                boxWidth = boxWidth,
                lateralScale = lateralScale,
                fontBase = fontBase,
                fontSlope = fontSlope,
                fontMin = fontMin,
                fontMax = fontMax,
                faceViewer = faceViewer,
                tiltDeg = tiltDeg,
                fillBrightness = fillBrightness,
                fillAlpha = fillAlpha,
                rimAlpha = rimAlpha,
                rimWidth = rimWidth,
                textWhiteMix = textWhiteMix
            };

            public void SanitizeAndClamp()
            {
                originOffset ??= new Vec3();
                originOffset.Clamp(4f, 4f, 6f);
                bottomY = Mathf.Clamp(Sanitize(bottomY, 0.205f), -1.5f, 3.5f);
                maxTopY = Mathf.Clamp(Sanitize(maxTopY, 0.78f), bottomY + 0.18f, 4.5f);
                tailMinY = Mathf.Clamp(Sanitize(tailMinY, 0.064f), -1.5f, bottomY);
                tailDrop = Mathf.Clamp(Sanitize(tailDrop, 0.155f), 0.03f, 0.85f);
                pitch = Mathf.Clamp(Sanitize(pitch, AudienceHall.Pitch), 0.35f, 1.6f);
                boxWidth = Sanitize(boxWidth, 0f);
                if (boxWidth > 0f) boxWidth = Mathf.Clamp(boxWidth, 0.45f, 3.2f);
                lateralScale = Mathf.Clamp(Sanitize(lateralScale, 1f), 0.45f, 1.35f);
                fontBase = Mathf.Clamp(Sanitize(fontBase, 0.056f), 0.01f, 0.25f);
                fontSlope = Mathf.Clamp(Sanitize(fontSlope, 0.082f), 0.01f, 0.3f);
                fontMin = Mathf.Clamp(Sanitize(fontMin, 0.097f), 0.04f, 0.35f);
                fontMax = Mathf.Clamp(Sanitize(fontMax, 0.14f), fontMin, 0.42f);
                faceViewer = Mathf.Clamp01(Sanitize(faceViewer, 0f));
                tiltDeg = Mathf.Clamp(Sanitize(tiltDeg, 0f), -25f, 35f);
                fillBrightness = Mathf.Clamp(Sanitize(fillBrightness, 0.008f), 0f, 0.45f);
                fillAlpha = Mathf.Clamp(Sanitize(fillAlpha, 1f), 0.2f, 1f);
                rimAlpha = Mathf.Clamp01(Sanitize(rimAlpha, 0.55f));
                rimWidth = Mathf.Clamp(Sanitize(rimWidth, 0.006f), 0.001f, 0.03f);
                textWhiteMix = Mathf.Clamp01(Sanitize(textWhiteMix, 0.56f));
            }
        }

        [Serializable]
        public sealed class WingTuning
        {
            public float gapScale = 1f;
            public float widthScale = 1f;
            public float bottomOffset = 0f;
            public float cantDeg = 10f;
            public float projectedScale = 0.70f;

            public WingTuning Clone() => new()
            {
                gapScale = gapScale,
                widthScale = widthScale,
                bottomOffset = bottomOffset,
                cantDeg = cantDeg,
                projectedScale = projectedScale
            };

            public void SanitizeAndClamp()
            {
                gapScale = Mathf.Clamp(Sanitize(gapScale, 1f), 0.1f, 4f);
                widthScale = Mathf.Clamp(Sanitize(widthScale, 1f), 0.4f, 2.5f);
                bottomOffset = Mathf.Clamp(Sanitize(bottomOffset, 0f), -3f, 3f);
                cantDeg = Mathf.Clamp(Sanitize(cantDeg, 10f), -20f, 55f);
                projectedScale = Mathf.Clamp(Sanitize(projectedScale, 0.70f), 0.25f, 1f);
            }
        }

        public Vec3 roomOffset = new();
        public Vec3 screenPosition; // null => keep prefab FixedScreen.localPosition
        public float? screenScale; // null => derive from prefab FixedScreen.localScale.x / Width
        public float? screenCurveRadius; // null => use scene default (0 = flat, >0 = concave radius in metres)
        public float? freeScreenMaxDistance; // null => use scene/host default (3.0m) when unlocking free screen
        public string foveation; // null => inherit descriptor/manifest; "off"/"low"/"medium"/"high"/"lowDynamic"/"mediumDynamic"/"highDynamic"/"default"
        public ComicTuning comic = new();
        public AudienceTuning audience = new();
        public WingTuning wing = new();

        public SceneFoveation? FoveationOverride =>
            SceneFoveationRules.TryParse(foveation, out var parsed) ? parsed : (SceneFoveation?)null;

        static readonly JsonSerializerSettings PopulateSettings = new()
        {
            ObjectCreationHandling = ObjectCreationHandling.Reuse,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            NullValueHandling = NullValueHandling.Ignore
        };

        public static VenueTuning Resolve(string embeddedJson, string sidecarJson)
        {
            var result = new VenueTuning();
            ApplyJson(result, embeddedJson, "embedded");
            SanitizeFoveation(result, null, "embedded");
            string embeddedFoveation = result.foveation;
            ApplyJson(result, sidecarJson, "sidecar");
            SanitizeFoveation(result, embeddedFoveation, "sidecar");
            result.SanitizeAndClamp();
            return result;
        }

        static void SanitizeFoveation(VenueTuning target, string fallback, string source)
        {
            if (target.foveation == null) return;
            if (SceneFoveationRules.TryParse(target.foveation, out var parsed))
            {
                target.foveation = SceneFoveationRules.FormatCanonical(parsed);
                return;
            }
            Debug.LogWarning($"[VenueTuning] Ignored invalid {source} foveation value '{target.foveation}'");
            target.foveation = fallback;
        }

        public static string SidecarPath(string packagesRoot, VirtualEnvironmentDescriptor descriptor)
        {
            if (string.IsNullOrEmpty(packagesRoot) || !descriptor || string.IsNullOrEmpty(descriptor.id))
                return null;
            return SidecarPath(packagesRoot, descriptor.id, descriptor.Creator != null);
        }

        public static string SidecarPath(string packagesRoot, string id, bool creator)
        {
            if (string.IsNullOrEmpty(packagesRoot) || string.IsNullOrEmpty(id))
                return null;
            string folder = creator ? Path.Combine(packagesRoot, SceneManifest.Folder) : packagesRoot;
            return Path.Combine(folder, id + SidecarSuffix);
        }

        public static string TryReadSidecar(string packagesRoot, VirtualEnvironmentDescriptor descriptor)
        {
            string path = SidecarPath(packagesRoot, descriptor);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxJsonBytes)
                {
                    Debug.LogWarning($"[VenueTuning] Ignored oversized or empty tuning file: {path}");
                    return null;
                }
                return File.ReadAllText(path);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VenueTuning] Could not read {path}: {e.Message}");
                return null;
            }
        }

        public static VenueTuning LoadEffective(string packagesRoot, VirtualEnvironmentDescriptor descriptor,
            string embeddedJson)
        {
            string sidecar = TryReadSidecar(packagesRoot, descriptor);
            return Resolve(embeddedJson, sidecar);
        }

#if UNITY_EDITOR
        public static string EditorPath(VirtualEnvironmentDescriptor descriptor)
        {
            if (!descriptor || descriptor.isPassthrough || descriptor.Creator != null) return null;
            string prefabPath = EnvironmentContent.EditorPath(descriptor);
            if (string.IsNullOrEmpty(prefabPath)) return null;
            string dir = Path.GetDirectoryName(prefabPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(dir)) return null;
            return dir + "/" + SceneManifest.TuningAsset + ".json";
        }

        public static string LoadEditorJson(VirtualEnvironmentDescriptor descriptor)
        {
            string path = EditorPath(descriptor);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try { return File.ReadAllText(path); }
            catch (Exception e)
            {
                Debug.LogWarning($"[VenueTuning] Could not read editor tuning {path}: {e.Message}");
                return null;
            }
        }

        public static VenueTuning LoadEditorTuningForFolder(string assetFolder)
        {
            if (string.IsNullOrEmpty(assetFolder)) return Identity;
            string path = assetFolder.TrimEnd('/', '\\') + "/" + SceneManifest.TuningAsset + ".json";
            if (!File.Exists(path)) return Identity;
            try { return Resolve(File.ReadAllText(path), null); }
            catch (Exception e)
            {
                Debug.LogWarning($"[VenueTuning] Could not parse {path}: {e.Message}");
                return Identity;
            }
        }
#endif

        static void ApplyJson(VenueTuning target, string raw, string source)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                string cleaned = CreatorScenes.StripTrailingCommas(raw);
                JsonConvert.PopulateObject(cleaned, target, PopulateSettings);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[VenueTuning] Ignored invalid {source} tuning JSON: {e.Message}");
            }
        }

        public void SanitizeAndClamp()
        {
            roomOffset ??= new Vec3();
            roomOffset.Clamp(8f, 6f, 20f);
            if (screenPosition != null)
            {
                screenPosition.x = Mathf.Clamp(Sanitize(screenPosition.x), -20f, 20f);
                screenPosition.y = Mathf.Clamp(Sanitize(screenPosition.y), -10f, 40f);
                screenPosition.z = Mathf.Clamp(Sanitize(screenPosition.z, FixedVenueAdapter.Distance), 1f, 100f);
            }
            if (screenScale.HasValue)
            {
                float s = Sanitize(screenScale.Value, float.NaN);
                screenScale = float.IsFinite(s) ? Mathf.Clamp(s, 0.25f, 12f) : (float?)null;
            }
            if (screenCurveRadius.HasValue)
            {
                float r = Sanitize(screenCurveRadius.Value, float.NaN);
                if (!float.IsFinite(r) || r <= 0f) screenCurveRadius = 0f;
                else screenCurveRadius = Mathf.Clamp(r, ScreenCurvatureRules.MinManifestCurveRadius, ScreenCurvatureRules.MaxCylinderRadius);
            }
            if (freeScreenMaxDistance.HasValue)
            {
                float d = Sanitize(freeScreenMaxDistance.Value, float.NaN);
                freeScreenMaxDistance = float.IsFinite(d) && d > 0f
                    ? Mathf.Clamp(d, ScreenCurvatureRules.MinVenueFreeScreenMaxDistance, ScreenCurvatureRules.MaxVenueFreeScreenMaxDistance)
                    : (float?)null;
            }
            if (foveation != null)
            {
                foveation = SceneFoveationRules.TryParse(foveation, out var parsedFov)
                    ? SceneFoveationRules.FormatCanonical(parsedFov)
                    : null;
            }
            comic ??= new ComicTuning();
            comic.SanitizeAndClamp();
            audience ??= new AudienceTuning();
            audience.SanitizeAndClamp();
            wing ??= new WingTuning();
            wing.SanitizeAndClamp();
        }

        static float Sanitize(float v, float fallback = 0f) => float.IsFinite(v) ? v : fallback;
    }
}
