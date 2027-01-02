using System;

namespace ABPlayer
{
    /// <summary>
    /// Passthrough keying mode for flat and VR180/360 compositor surfaces.
    /// Modes are mutually exclusive; re-selecting the active mode toggles back to Off.
    /// </summary>
    public enum ChromaKeyMode
    {
        Off = 0,
        GreenScreen = 1,
        BlueScreen = 2,
        NativeAlpha = 3
    }

    public struct ChromaKeyConfig
    {
        public ChromaKeyMode Mode;
        public float Tolerance;
        public float Smoothness;
        public float SpillSuppression;

        public ChromaKeyConfig(ChromaKeyMode mode, float tolerance, float smoothness, float spillSuppression)
        {
            Mode = ChromaKeyRules.SanitizeMode((int)mode);
            Tolerance = ChromaKeyRules.ClampTolerance(tolerance);
            Smoothness = ChromaKeyRules.ClampSmoothness(smoothness);
            SpillSuppression = ChromaKeyRules.ClampSpillSuppression(spillSuppression);
        }

        public static ChromaKeyConfig Defaults => new ChromaKeyConfig(
            ChromaKeyMode.Off,
            ChromaKeyRules.DefaultTolerance,
            ChromaKeyRules.DefaultSmoothness,
            ChromaKeyRules.DefaultSpillSuppression);

        public ChromaKeyConfig Clamped()
        {
            return new ChromaKeyConfig(Mode, Tolerance, Smoothness, SpillSuppression);
        }

        public bool IsActive => Mode != ChromaKeyMode.Off;
        public bool UsesColorKey => Mode == ChromaKeyMode.GreenScreen || Mode == ChromaKeyMode.BlueScreen;
    }

    public enum OnDevice3DWarmupAction
    {
        KeepWaiting = 0,
        Completed = 1,
        CancelledByChroma = 2,
        Failed = 3
    }

    public struct ChromaKeySampleResult
    {
        public float R;
        public float G;
        public float B;
        public float Alpha;
        public float ChromaDistance;
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) ChromaKey / Native Alpha Passthrough and VR180
    /// vertical disparity calibration math mirrored line-for-line in FlatVideo.frag.
    /// </summary>
    public static class ChromaKeyRules
    {
        public const float ToleranceMin = 0.05f;
        public const float ToleranceMax = 0.60f;
        public const float DefaultTolerance = 0.26f;

        public const float SmoothnessMin = 0.01f;
        public const float SmoothnessMax = 0.30f;
        public const float DefaultSmoothness = 0.08f;

        public const float SpillSuppressionMin = 0.0f;
        public const float SpillSuppressionMax = 1.0f;
        public const float DefaultSpillSuppression = 0.65f;

        public const float Vr180VerticalOffsetMin = -0.04f;
        public const float Vr180VerticalOffsetMax = 0.04f;
        public const float Vr180VerticalOffsetStep = 0.002f;

        // Exact BT.709 YCbCr constants matching FlatVideo.frag:
        //   Y  = 0.2126*R + 0.7152*G + 0.0722*B
        //   Cb = (B - Y) / 1.8556
        //   Cr = (R - Y) / 1.5748
        public const float GreenTargetCb = -0.3854279f;
        public const float GreenTargetCr = -0.4541529f;
        public const float BlueTargetCb = 0.5000000f;
        public const float BlueTargetCr = -0.0458471f;

        const float InvCbScale = 0.53890925f; // 1.0 / 1.8556
        const float InvCrScale = 0.63500127f; // 1.0 / 1.5748

        public static ChromaKeyMode SanitizeMode(int rawMode)
        {
            if (rawMode < (int)ChromaKeyMode.Off || rawMode > (int)ChromaKeyMode.NativeAlpha)
                return ChromaKeyMode.Off;
            return (ChromaKeyMode)rawMode;
        }

        public static ChromaKeyMode ToggleMode(ChromaKeyMode current, ChromaKeyMode requested)
        {
            ChromaKeyMode cleanReq = SanitizeMode((int)requested);
            if (cleanReq == ChromaKeyMode.Off || cleanReq == current)
                return ChromaKeyMode.Off;
            return cleanReq;
        }

        public static bool CanEnableOnDevice3D(ChromaKeyMode chromaMode)
        {
            return SanitizeMode((int)chromaMode) == ChromaKeyMode.Off;
        }

        /// <summary>
        /// Evaluates pending on-device 3D warmup without poisoning depthFailed when ChromaKey
        /// intentionally aborts an in-flight warmup.
        /// </summary>
        public static OnDevice3DWarmupAction EvaluateOnDevice3DWarmup(
            bool isWarmupPending,
            bool isOnDevice3DActive,
            bool isOnDevice3DRequested,
            ChromaKeyMode chromaMode)
        {
            if (!isWarmupPending) return OnDevice3DWarmupAction.KeepWaiting;
            if (!CanEnableOnDevice3D(chromaMode)) return OnDevice3DWarmupAction.CancelledByChroma;
            if (isOnDevice3DActive) return OnDevice3DWarmupAction.Completed;
            if (!isOnDevice3DRequested) return OnDevice3DWarmupAction.Failed;
            return OnDevice3DWarmupAction.KeepWaiting;
        }

        public static string ModeLabel(ChromaKeyMode mode)
        {
            switch (mode)
            {
                case ChromaKeyMode.GreenScreen: return "绿幕";
                case ChromaKeyMode.BlueScreen: return "蓝幕";
                case ChromaKeyMode.NativeAlpha: return "透明通道";
                default: return "关闭";
            }
        }

        public static float ClampTolerance(float value)
        {
            if (!IsFinite(value)) return DefaultTolerance;
            return Clamp(value, ToleranceMin, ToleranceMax);
        }

        public static float ClampSmoothness(float value)
        {
            if (!IsFinite(value)) return DefaultSmoothness;
            return Clamp(value, SmoothnessMin, SmoothnessMax);
        }

        public static float ClampSpillSuppression(float value)
        {
            if (!IsFinite(value)) return DefaultSpillSuppression;
            return Clamp(value, SpillSuppressionMin, SpillSuppressionMax);
        }

        public static ChromaKeyConfig ClampConfig(ChromaKeyConfig config)
        {
            return config.Clamped();
        }

        public static float ClampVr180VerticalOffset(float offset)
        {
            if (!IsFinite(offset)) return 0f;
            float clamped = Clamp(offset, Vr180VerticalOffsetMin, Vr180VerticalOffsetMax);
            return Math.Abs(clamped) < 0.00005f ? 0f : clamped;
        }

        public static float StepVr180VerticalOffset(float current, float delta)
        {
            float safeCur = ClampVr180VerticalOffset(current);
            if (!IsFinite(delta)) return safeCur;
            float stepped = (float)Math.Round((safeCur + delta) * 2000.0) / 2000f;
            return ClampVr180VerticalOffset(stepped);
        }

        /// <summary>
        /// Mirrors FlatVideo.frag's stereo eye vertical alignment UV shift and strict eye-bound clamp
        /// (left eye +0.5 * offset, right eye -0.5 * offset, clamped strictly inside [eyeMinY, eyeMaxY]).
        /// </summary>
        public static float ComputePanoEyeVerticalSampleY(
            float eyeUvY,
            bool isRightEye,
            float verticalOffset,
            float eyeMinY,
            float eyeMaxY)
        {
            float eye = isRightEye ? 1f : 0f;
            float off = ClampVr180VerticalOffset(verticalOffset);
            float shiftedEyeUv = Clamp(eyeUvY + (0.5f - eye) * off, 0f, 1f);
            float lo = Math.Min(eyeMinY, eyeMaxY);
            float hi = Math.Max(eyeMinY, eyeMaxY);
            float mapped = lo + shiftedEyeUv * (hi - lo);
            return Clamp(mapped, lo, hi);
        }

        public static void RgbToBt709CbCr(float r, float g, float b, out float cb, out float cr)
        {
            float rc = Clamp(IsFinite(r) ? r : 0f, 0f, 1f);
            float gc = Clamp(IsFinite(g) ? g : 0f, 0f, 1f);
            float bc = Clamp(IsFinite(b) ? b : 0f, 0f, 1f);
            float y = 0.2126f * rc + 0.7152f * gc + 0.0722f * bc;
            cb = (bc - y) * InvCbScale;
            cr = (rc - y) * InvCrScale;
        }

        public static bool GetTargetCbCr(ChromaKeyMode mode, out float targetCb, out float targetCr)
        {
            if (mode == ChromaKeyMode.GreenScreen)
            {
                targetCb = GreenTargetCb;
                targetCr = GreenTargetCr;
                return true;
            }
            if (mode == ChromaKeyMode.BlueScreen)
            {
                targetCb = BlueTargetCb;
                targetCr = BlueTargetCr;
                return true;
            }
            targetCb = 0f;
            targetCr = 0f;
            return false;
        }

        /// <summary>
        /// Reference CPU evaluation mirroring FlatVideo.frag::applyChromaKey line-for-line
        /// (pre-saturation key color -> key alpha &amp; spill mask; post-saturation output color -> despill).
        /// </summary>
        public static ChromaKeySampleResult EvaluatePixel(
            float r,
            float g,
            float b,
            float srcAlpha,
            ChromaKeyConfig config)
        {
            return EvaluatePixel(r, g, b, r, g, b, srcAlpha, config);
        }

        public static ChromaKeySampleResult EvaluatePixelWithSaturation(
            float r,
            float g,
            float b,
            float srcAlpha,
            float saturation,
            ChromaKeyConfig config)
        {
            float rc = Clamp(IsFinite(r) ? r : 0f, 0f, 1f);
            float gc = Clamp(IsFinite(g) ? g : 0f, 0f, 1f);
            float bc = Clamp(IsFinite(b) ? b : 0f, 0f, 1f);
            float sat = Clamp(IsFinite(saturation) ? saturation : 1f, 0f, 2f);
            float y = 0.2126f * rc + 0.7152f * gc + 0.0722f * bc;
            float outR = Math.Abs(sat - 1f) <= 0.001f ? rc : Clamp(y + (rc - y) * sat, 0f, 1f);
            float outG = Math.Abs(sat - 1f) <= 0.001f ? gc : Clamp(y + (gc - y) * sat, 0f, 1f);
            float outB = Math.Abs(sat - 1f) <= 0.001f ? bc : Clamp(y + (bc - y) * sat, 0f, 1f);
            return EvaluatePixel(rc, gc, bc, outR, outG, outB, srcAlpha, config);
        }

        public static ChromaKeySampleResult EvaluatePixel(
            float keyR,
            float keyG,
            float keyB,
            float outR,
            float outG,
            float outB,
            float srcAlpha,
            ChromaKeyConfig config)
        {
            float kR = Clamp(IsFinite(keyR) ? keyR : 0f, 0f, 1f);
            float kG = Clamp(IsFinite(keyG) ? keyG : 0f, 0f, 1f);
            float kB = Clamp(IsFinite(keyB) ? keyB : 0f, 0f, 1f);
            float rc = Clamp(IsFinite(outR) ? outR : 0f, 0f, 1f);
            float gc = Clamp(IsFinite(outG) ? outG : 0f, 0f, 1f);
            float bc = Clamp(IsFinite(outB) ? outB : 0f, 0f, 1f);
            float ac = Clamp(IsFinite(srcAlpha) ? srcAlpha : 1f, 0f, 1f);
            ChromaKeyConfig cfg = config.Clamped();

            if (cfg.Mode == ChromaKeyMode.Off)
            {
                return new ChromaKeySampleResult { R = rc, G = gc, B = bc, Alpha = 1f, ChromaDistance = 1f };
            }

            if (cfg.Mode == ChromaKeyMode.NativeAlpha)
            {
                return new ChromaKeySampleResult { R = rc, G = gc, B = bc, Alpha = ac, ChromaDistance = 1f };
            }

            RgbToBt709CbCr(kR, kG, kB, out float cb, out float cr);
            GetTargetCbCr(cfg.Mode, out float tCb, out float tCr);

            float dCb = cb - tCb;
            float dCr = cr - tCr;
            float dist = (float)Math.Sqrt(dCb * dCb + dCr * dCr);

            float tol = cfg.Tolerance;
            bool isBlue = cfg.Mode == ChromaKeyMode.BlueScreen;
            float key = isBlue ? kB : kG;
            float other = Math.Max(kR, isBlue ? kG : kB);
            tol += Math.Min(0.06f, 0.25f * tol) * Smoothstep(0f, 0.25f, key - 3f * other);
            float sm = cfg.Smoothness;
            float spill = cfg.SpillSuppression;

            float keyAlpha = Smoothstep(tol, tol + sm, dist);
            float spillMask = 1f - Smoothstep(tol, tol + sm + 0.06f, dist);
            float spillAmt = spill * spillMask;

            if (isBlue)
            {
                float maxRg = Math.Max(rc, gc);
                float excess = Math.Max(bc - maxRg, 0f);
                bc = Clamp(bc - excess * spillAmt, 0f, 1f);
            }
            else
            {
                float maxRb = Math.Max(rc, bc);
                float excess = Math.Max(gc - maxRb, 0f);
                gc = Clamp(gc - excess * spillAmt, 0f, 1f);
            }

            return new ChromaKeySampleResult
            {
                R = rc,
                G = gc,
                B = bc,
                Alpha = keyAlpha,
                ChromaDistance = dist
            };
        }

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float span = edge1 - edge0;
            if (span <= 1e-6f) return x < edge0 ? 0f : 1f;
            float t = Clamp((x - edge0) / span, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        static float Clamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }
    }
}
