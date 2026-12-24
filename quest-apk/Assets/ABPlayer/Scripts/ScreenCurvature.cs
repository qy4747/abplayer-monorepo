using System;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Runtime source of truth for screen curvature across free screens and fixed curved venues.
    /// UI panels stay flat; only the screen surface and screen-bound overlays (hole punch, glow,
    /// subtitles, danmaku, raycast) follow this geometry.
    /// </summary>
    public static class ScreenCurvature
    {
        public const string PrefsKey = "ABPlayer.ScreenCurvaturePreset";

        static bool initialized;
        static ScreenCurvaturePreset freePreset = ScreenCurvaturePreset.Flat;

        public static event Action Changed;

        public static ScreenCurvaturePreset FreePreset
        {
            get
            {
                EnsureLoaded();
                return freePreset;
            }
        }

        static void EnsureLoaded()
        {
            if (initialized) return;
            initialized = true;
            freePreset = ScreenCurvatureRules.ClampPreset(PlayerPrefs.GetInt(PrefsKey, (int)ScreenCurvaturePreset.Flat));
        }

        public static void SetFreePreset(ScreenCurvaturePreset preset, bool persist = true)
        {
            EnsureLoaded();
            preset = ScreenCurvatureRules.ClampPreset((int)preset);
            if (freePreset == preset) return;
            freePreset = preset;
            if (persist)
            {
                PlayerPrefs.SetInt(PrefsKey, (int)preset);
                PlayerPrefs.Save();
            }
            Changed?.Invoke();
        }

        internal static void NotifyGeometryChanged() => Changed?.Invoke();

        public static Transform ResolveEyeTransform()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        /// <summary>
        /// Resolves the effective world-space cylinder radius (meters) for the given screen transform.
        /// Returns 0 when flat (or in panorama mode).
        /// </summary>
        public static float ResolveEffectiveRadius(Transform screen, Transform eye = null)
        {
            if (!screen) return 0f;
            var player = MyVulkanSurfacePlugin.Instance;
            if (player && player.IsPanoMode != null && player.IsPanoMode.Value)
                return 0f;

            Vector3 lossy = screen.lossyScale;
            float arcWidth = Mathf.Abs(lossy.x);
            if (arcWidth <= 0.05f) return 0f;

            if (FixedVenueAdapter.IsSeated)
            {
                return ScreenCurvatureRules.ResolveFixedVenueRadius(FixedVenueAdapter.ActiveCurveRadius, arcWidth);
            }

            var preset = FreePreset;
            if (preset == ScreenCurvaturePreset.Flat) return 0f;

            if (!eye) eye = ResolveEyeTransform();
            float eyeForwardDist = ABPlayer.Interaction.ScreenSpatialLimits.DefaultDistance;
            float eyePerpSq = 0f;
            if (eye)
            {
                Vector3 screenToEye = eye.position - screen.position;
                eyeForwardDist = -Vector3.Dot(screenToEye, screen.forward);
                eyePerpSq = Mathf.Max(0f, screenToEye.sqrMagnitude - eyeForwardDist * eyeForwardDist);
            }

            return ScreenCurvatureRules.ResolveFreeScreenRadius(preset, arcWidth, eyeForwardDist, eyePerpSq);
        }

        /// <summary>
        /// Resolves the cylinder radius in the screen parent's local units (for screen-local handles and GlowingMesh).
        /// </summary>
        public static float ResolveEffectiveLocalRadius(Transform screen, Transform eye = null)
        {
            float worldR = ResolveEffectiveRadius(screen, eye);
            if (worldR <= 0f || !screen) return 0f;
            float parentScale = screen.parent ? Mathf.Abs(screen.parent.lossyScale.x) : 1f;
            return parentScale > 1e-4f ? worldR / parentScale : worldR;
        }

        /// <summary>
        /// Computes OVROverlay position, rotation, and scale for either Quad (radius &lt;= 0) or Cylinder (radius &gt; 0).
        /// </summary>
        public static void ComputeOverlayPose(
            Transform screen, float radius,
            out Vector3 position, out Quaternion rotation, out Vector3 scale)
        {
            if (!screen)
            {
                position = Vector3.zero;
                rotation = Quaternion.identity;
                scale = Vector3.one;
                return;
            }
            rotation = screen.rotation;
            Vector3 lossy = screen.lossyScale;
            if (radius <= 0f)
            {
                position = screen.position;
                scale = lossy;
                return;
            }
            position = screen.position - screen.forward * radius;
            scale = new Vector3(Mathf.Abs(lossy.x), Mathf.Abs(lossy.y), radius);
        }
    }
}
