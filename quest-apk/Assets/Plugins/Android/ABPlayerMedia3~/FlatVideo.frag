#extension GL_OES_EGL_image_external : require
#ifdef GL_FRAGMENT_PRECISION_HIGH
precision highp float;
#else
precision mediump float;
#endif

#if defined(ABPLAYER_ENABLE_DV5) || defined(ABPLAYER_HDR_HIGHP_SAMPLER)
#ifdef GL_FRAGMENT_PRECISION_HIGH
uniform highp samplerExternalOES uTexture;
#else
uniform samplerExternalOES uTexture;
#endif
#else
uniform samplerExternalOES uTexture;
#endif
varying vec2 vTexCoord;
uniform float uAspectRatio;
uniform float uCornerRNorm;
uniform float uFeatherWidth;
uniform float uCrop;
uniform float uPanoDisparity;
uniform float uPanoZoom;
uniform float uPanoVerticalOffset;
uniform float uEyeSwap;
uniform float uLayout;
uniform vec2 uTexel;
uniform mat4 uTransform;
uniform float uTransition;
// 0 = flat compositor, 1 = VR180 compositor, 2 = source-packed Unity lighting, 3 = spherical equirect Unity lighting, 4 = full-frame mono RGB for Unity on-device 3D.
uniform float uOutput;
uniform float uSharedMono;
uniform float uPicoPanoWrap;
uniform float uRoomTransmission;
uniform vec2 uLightFootprint;
uniform float uImmersive;
uniform float uSliderValue;
uniform float uRelightBlend;
uniform float uPreviewMode;
uniform float uPreviewHorizontalFov;
uniform float uBlurStrength;
// 2D <-> 3D optical lens depth wave on a stereo input (v2).
// 0 (also unset default) = full depth, 1 = both eyes show FX_MONO_EYE.
// Send linearly; the shader eases it. Animate 1 -> 0 after switching to the stereo
// track (0.65-0.85 s), and 0 -> 1 before switching back to 2D (0.45-0.6 s).
uniform float uFlatten;
// Wave origin relative to the screen centre, in eye UV (y grows downwards).
uniform vec2 uFxOriginOffset;
// On-device real-time 2D->3D precomputed 2-eye relief offset map (1-tap per 4K60 pixel on _flatOverlay).
uniform sampler2D uWarpMapTex;
uniform sampler2D uCutGuardTex;
uniform float uOnDevice3D;
uniform float uDepthMix;
uniform float uWarpScale;
uniform float uWarpBias;
uniform vec2 uWarpTexSize;
uniform float uHeldFrame;
uniform sampler2D uHeldY;
uniform sampler2D uHeldUV;
uniform float uSyncPulse;
uniform float uSyncWave;
uniform float uOutwardPad;
// Per-frame precomputed videoAlpha constants from VideoOutput.java:
// uAlphaA = (k, q, max(feather, 0.00001), separator), uAlphaB = (innerRatio, f0, kRel, relight).
uniform vec4 uAlphaA;
uniform vec4 uAlphaB;
// > 0.5 when pure 2D flat overlay renders only the left half (w/2 x h) of the SBS surface.
uniform float uMonoHalf;
// Decoupling Hook #2: Resolution-agnostic SR (SGSR v1 + RCAS / Anime Luma restore).
// Operates strictly in eyeUV + uTexel coordinates with zero hardcoded layer dimensions, compatible
// with Quest uMonoHalf and PICO Space Pro uSharedMono / 4K layers.
uniform float uSrMode;
uniform float uSrStrength;
#if defined(ABPLAYER_ENABLE_DV5) || defined(ABPLAYER_HDR_HIGHP_SAMPLER)
#ifdef GL_FRAGMENT_PRECISION_HIGH
uniform highp sampler2D uSrLumaTex;
#else
uniform sampler2D uSrLumaTex;
#endif
#else
uniform sampler2D uSrLumaTex;
#endif
// BT.709 display-domain saturation multiplier (1.0 = exact neutral pass-through).
uniform float uSaturation;

#ifdef ABPLAYER_FX_TUNING
uniform float uFxBand;
uniform float uFxGlow;
uniform float uFxRefract;
uniform float uFxChroma;
uniform float uFxPop;
uniform float uFxShape;
uniform vec3 uFxTint;
#define FX_BAND uFxBand
#define FX_GLOW uFxGlow
#define FX_REFRACT uFxRefract
#define FX_CHROMA uFxChroma
#define FX_POP uFxPop
#define FX_SHAPE uFxShape
#define FX_TINT uFxTint
#else
// Sculpted optical lens wave width in screen heights.
#define FX_BAND 0.36
// Translucent lens-caustic filament + trailing spatial aura intensity.
#define FX_GLOW 0.88
// Peak radial refraction ripple in screen heights. Identical in both eyes (zero false disparity).
#define FX_REFRACT 0.026
// Subtle RGB lens chromatic dispersion strictly along the thin caustic crest (zero disparity).
#define FX_CHROMA 0.013
// Gentle radial micro-breathing as depth awakens; settles to 0 immediately behind the wave.
#define FX_POP 0.022
// 0 = circular lens wave, 1 = two vertical fronts that open sideways.
#define FX_SHAPE 0.0
#define FX_TINT vec3(0.46, 0.90, 1.00)
#endif
// The eye both eyes see while flattened: 0 = left, 1 = right.
#define FX_MONO_EYE 0.0

float videoAlpha(vec2 eyeUV, float overlapCrop) {
    float halfMaskWidth = max(0.5 * (1.0 - overlapCrop) * uAspectRatio, 0.0);
    float nx = (eyeUV.x - 0.5) * uAspectRatio;
    float ny = eyeUV.y - 0.5;
    float r = uCornerRNorm;
    float dx = abs(nx) - (halfMaskWidth - r);
    float dy = abs(ny) - (0.5 - r);

    // Complement the SpatialVideoGlowing pass in Unity's eye buffer.
    float k, q, feather, separator, innerRatio, f0, kRel, relight;
    if (uAlphaA.z > 0.0) {
        k = uAlphaA.x;
        q = uAlphaA.y;
        feather = uAlphaA.z;
        separator = uAlphaA.w;
        innerRatio = uAlphaB.x;
        f0 = uAlphaB.y;
        kRel = uAlphaB.z;
        relight = uAlphaB.w;
    } else {
        float immersive = clamp(uImmersive, 0.0, 1.0);
        float slider = clamp(uSliderValue, 0.0, 1.0);
        relight = clamp(uRelightBlend, 0.0, 1.0);
        float invHeight = 0.084 / max(uFeatherWidth, 0.001);
        k = mix(16.0, 1.5 + 3.5 * (1.0 - slider), immersive) * invHeight;
        q = mix(0.4, 0.3, immersive);
        innerRatio = (1.0 - 0.6 * (1.0 - slider)) * immersive;
        feather = max(mix(uFeatherWidth, uFeatherWidth * (0.2 / 0.084), immersive) * mix(1.0, 0.64, relight), 0.00001);
        separator = -2.0 * q / (k * (1.0 - q));
        f0 = mix(0.26, 0.34, immersive);
        kRel = mix(18.0, 6.0 + 6.0 * (1.0 - slider), immersive) * invHeight;
    }

    // Fast opaque-interior early-out (0.0 error verified against full SDF):
    // when dx < opaqueLimit && dy < opaqueLimit, dist is guaranteed strictly below both thresholds.
    float sepLimit = separator * (1.0 - innerRatio);
    float opaqueLimit = min(-feather, sepLimit);
    if (dx < opaqueLimit && dy < opaqueLimit) return 1.0;

    float externalDist = length(max(vec2(dx, dy), 0.0)) - r;
    float diff = dx - dy;
    float internalCorner = -0.5 * (sqrt(max(2.0 * r * r - diff * diff, 0.0)) - dx - dy);
    float internalDist = abs(diff) < r ? internalCorner : -min(abs(dx - r), abs(dy - r));
    float dist = externalDist > 0.0 ? externalDist : internalDist;
    if (dist <= -feather && dist < sepLimit) return 1.0;

    float glow = 1.0 - clamp(-dist / feather, 0.0, 1.0);
    float screen = 1.0 - (4.0 * glow * glow * glow - 3.0 * glow * glow * glow * glow);
    float distanceToEdge = dist + separator * innerRatio;
    float outer = (1.0 - q) / (1.0 + k * distanceToEdge);
    float numerator = k * distanceToEdge * (1.0 - q) + 2.0 * q;
    float inner = distanceToEdge < separator ? 1.0 : 1.0 - numerator * numerator / (4.0 * q);
    float totalOrig = clamp(distanceToEdge > 0.0 ? outer : inner, 0.0, 1.0);
    float totalRel = dist > 0.0 ? f0 / (1.0 + kRel * dist) : (1.0 - (1.0 - f0) * glow * glow);
    float total = mix(totalOrig, totalRel, relight);
    float passthroughAlpha = (1.0 - screen) * total;
    return clamp(screen * total / max(1.0 - passthroughAlpha, 0.001), 0.0, 1.0);
}

float outwardMeanVideoAlpha(vec2 eyeUV, float overlapCrop) {
    // Pure averaged-color outward mode (no video pixel stretching):
    // Keep >95% interior video 100% opaque with a narrow 2.2cm anti-aliased edge
    // that hands off cleanly into SpatialVideoGlowing's _FilteredSmooth32Tex mean-color aura.
    float halfMaskWidth = max(0.5 * (1.0 - overlapCrop) * uAspectRatio, 0.0);
    float nx = (eyeUV.x - 0.5) * uAspectRatio;
    float ny = eyeUV.y - 0.5;
    float invHeight = 0.084 / max(uFeatherWidth, 0.001);
    float r = min(0.022 / invHeight, min(halfMaskWidth, 0.5) * 0.45);
    vec2 qBox = abs(vec2(nx, ny)) - (vec2(halfMaskWidth, 0.5) - vec2(r));
    float dist = length(max(qBox, 0.0)) + min(max(qBox.x, qBox.y), 0.0) - r;
    if (dist >= 0.0) return 0.0;

    float feather = max(0.022 / invHeight, 0.0005);
    if (dist <= -feather) return 1.0;

    float immersive = clamp(uImmersive, 0.0, 1.0);
    float relight = clamp(uRelightBlend, 0.0, 1.0);
    float glow = 1.0 - clamp(-dist / feather, 0.0, 1.0);
    float screen = 1.0 - (4.0 * glow * glow * glow - 3.0 * glow * glow * glow * glow);
    float fEdge = mix(0.76, 0.82, immersive);
    float totalOrig = 1.0 - (1.0 - fEdge) * glow * glow;
    float f0 = mix(0.32, 0.42, immersive);
    float totalRel = 1.0 - (1.0 - f0) * glow * glow;
    float total = mix(totalOrig, totalRel, relight);
    float passthroughAlpha = (1.0 - screen) * total;
    return clamp(screen * total / max(1.0 - passthroughAlpha, 0.001), 0.0, 1.0);
}

float cleanRoundedCornerAlpha(vec2 eyeUV, float overlapCrop) {
    float halfMaskWidth = max(0.5 * (1.0 - overlapCrop) * uAspectRatio, 0.0);
    float nx = (eyeUV.x - 0.5) * uAspectRatio;
    float ny = eyeUV.y - 0.5;
    float r = clamp(uCornerRNorm, 0.001, min(halfMaskWidth, 0.5) * 0.45);
    vec2 qBox = abs(vec2(nx, ny)) - (vec2(halfMaskWidth, 0.5) - vec2(r));
    float dist = length(max(qBox, 0.0)) + min(max(qBox.x, qBox.y), 0.0) - r;
    // Keep alpha=0 strictly inside the OVROverlay quad boundary with a smooth ~3px AA band
    // so tilted VR quad borders never hard-clip non-zero texels or shimmer on head movement.
    const float safeInset = 0.003;
    const float aa = 0.0045;
    return 1.0 - smoothstep(-(safeInset + aa), -safeInset, dist);
}

#ifndef ABPLAYER_FAST_FLAT
vec2 previewUV(vec2 eyeUV) {
    float hfov = clamp(uPreviewHorizontalFov, 35.0, 170.0) * 0.01745329252;
    float vfov = 2.0 * atan(tan(hfov * 0.5) / max(uAspectRatio, 0.001));
    vec2 ndc = vec2(eyeUV.x * 2.0 - 1.0, (0.5 - eyeUV.y) * 2.0);
    vec3 dir = normalize(vec3(ndc.x * tan(hfov * 0.5), ndc.y * tan(vfov * 0.5), 1.0));
    float longitude = uPreviewMode > 1.5 ? 6.28318530718 : 3.14159265359;
    return vec2(0.5 + atan(dir.x, dir.z) / longitude,
                0.5 - asin(clamp(dir.y, -1.0, 1.0)) / 3.14159265359);
}
#endif

// BEGIN_HDR_TO_SDR
// 0 SDR/passthrough, 1 PQ (ST.2084), 2 HLG (ARIB STD-B67).
// The external OES sampler has already applied the YCbCr matrix.
uniform float uHdrTransfer;
vec3 toSdr(vec3 code) {
    if (uHdrTransfer < 0.5) return code;
    vec3 v = clamp(code, 0.0, 1.0);
    vec3 linear2020;
    if (uHdrTransfer < 1.5) {
        vec3 p = pow(v, vec3(32.0 / 2523.0));
        vec3 n = max(p - 0.8359375, vec3(0.0)) / max(18.8515625 - 18.6875 * p, vec3(1e-6));
        linear2020 = pow(n, vec3(16384.0 / 2610.0)) * (10000.0 / 203.0);
    } else {
        vec3 lo = v * v / 3.0;
        vec3 hi = (exp((v - 0.55991073) / 0.17883277) + 0.28466892) / 12.0;
        vec3 scene = mix(lo, hi, step(vec3(0.5), v));
        float lum = max(dot(scene, vec3(0.2627, 0.6780, 0.0593)), 1e-6);
        linear2020 = scene * pow(lum, 0.2) * (1000.0 / 203.0);
    }
    // Linear BT.2020 -> BT.709, then a continuous luminance shoulder.
    vec3 rgb = mat3(1.660491, -0.124550, -0.018151,
                   -0.587641,  1.132900, -0.100579,
                   -0.072850, -0.008350,  1.118730) * linear2020;
    float y = dot(linear2020, vec3(0.2627, 0.6780, 0.0593));
    float mapped = y < 0.6 ? y : 1.0 - 0.16 / (y - 0.2);
    rgb = clamp(rgb * (mapped / max(y, 0.000001)), 0.0, 1.0);
    return mix(12.92 * rgb, 1.055 * pow(rgb, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), rgb));
}
// END_HDR_TO_SDR

#ifdef ABPLAYER_ENABLE_DV5
// Dolby Vision Profile 5 (ICtCp PQ) -> BT.2020 restoration strictly isolated from BASE/FAST_FLAT/INLINE_SGSR.
// uDv5OutputHdr: 0 = 8-bit SDR BT.709 sRGB tone-mapped, 1 = 10-bit HDR BT.2020 PQ direct output.
// uDv5InputMode: 0 = direct (I, Ct+0.5, Cp+0.5), 1 = undo BT.2020 NCL OES YCbCr, 2 = undo BT.709 OES YCbCr.
uniform float uDv5OutputHdr;
uniform float uDv5InputMode;

vec3 dv5PqEotf(vec3 v) {
    vec3 c = clamp(v, 0.0, 1.0);
    vec3 p = pow(c, vec3(32.0 / 2523.0));
    vec3 n = max(p - 0.8359375, vec3(0.0)) / max(18.8515625 - 18.6875 * p, vec3(1e-6));
    return pow(n, vec3(16384.0 / 2610.0));
}

vec3 dv5PqOetf(vec3 linear01) {
    vec3 l = clamp(linear01, 0.0, 1.0);
    vec3 lm = pow(l, vec3(2610.0 / 16384.0));
    vec3 num = 0.8359375 + 18.8515625 * lm;
    vec3 den = 1.0 + 18.6875 * lm;
    return clamp(pow(num / den, vec3(2523.0 / 32.0)), 0.0, 1.0);
}

vec3 dv5IctcpToOutput(vec3 sampleRgb) {
    float iVal;
    float ctVal;
    float cpVal;
    if (uDv5InputMode < 0.5) {
        iVal = sampleRgb.r;
        ctVal = sampleRgb.g - 0.5;
        cpVal = sampleRgb.b - 0.5;
    } else if (uDv5InputMode > 1.5) {
        iVal = dot(sampleRgb, vec3(0.2126, 0.7152, 0.0722));
        ctVal = (sampleRgb.b - iVal) * (1.0 / 1.8556);
        cpVal = (sampleRgb.r - iVal) * (1.0 / 1.5748);
    } else {
        iVal = dot(sampleRgb, vec3(0.2627, 0.6780, 0.0593));
        ctVal = (sampleRgb.b - iVal) * (1.0 / 1.8814);
        cpVal = (sampleRgb.r - iVal) * (1.0 / 1.4746);
    }
    // ITU-R BT.2100-2 Table 7 inverse ICtCp -> PQ L'M'S' (GLSL mat3 is column-major).
    vec3 lmsPq = mat3(
        1.0,           1.0,           1.0,
        0.0086090370, -0.0086090370,  0.5600313357,
        0.1110296250, -0.1110296250, -0.3206271750
    ) * vec3(iVal, ctVal, cpVal);
    vec3 lmsLin = dv5PqEotf(lmsPq);
    // Exact inverse ITU-R BT.2100-2 Table 7 linear LMS -> linear BT.2020 RGB (column-major).
    vec3 lin2020 = max(mat3(
        3.4366066943, -0.7913295556, -0.0259498997,
       -2.5064521187,  1.9836004518, -0.0989137147,
        0.0698454243, -0.1922708962,  1.1248636144
    ) * lmsLin, vec3(0.0));
    if (uDv5OutputHdr > 0.5) {
        return dv5PqOetf(lin2020);
    }
    vec3 linear2020Ref = lin2020 * (10000.0 / 203.0);
    vec3 rgb = mat3(1.660491, -0.124550, -0.018151,
                   -0.587641,  1.132900, -0.100579,
                   -0.072850, -0.008350,  1.118730) * linear2020Ref;
    float y = dot(linear2020Ref, vec3(0.2627, 0.6780, 0.0593));
    float mapped = y < 0.6 ? y : 1.0 - 0.16 / (y - 0.2);
    rgb = clamp(rgb * (mapped / max(y, 0.000001)), 0.0, 1.0);
    return mix(12.92 * rgb, 1.055 * pow(rgb, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), rgb));
}
#endif

vec3 applySaturation(vec3 rgb, float sat) {
    if (abs(sat - 1.0) <= 0.001) return rgb;
    float y = dot(rgb, vec3(0.2126, 0.7152, 0.0722));
    return clamp(mix(vec3(y), rgb, sat), 0.0, 1.0);
}

#ifdef ABPLAYER_PICO_COLOR_LUT
// B3110 Display P3 1024x2 RGBA16F hardware-filtered 1D LUT (0 pow()/exp() per pixel).
// Strictly gated behind ABPLAYER_PICO_COLOR_LUT so Quest/base variants incur zero VGPR or sampler cost.
#ifdef GL_FRAGMENT_PRECISION_HIGH
uniform highp sampler2D uColorLut;
#else
uniform sampler2D uColorLut;
#endif
// 0 = disabled, 1 = calibrate SDR (BT.709 sRGB -> Display P3 sRGB at output),
// 2 = B3110 156-nit HDR10 PQ -> BT.2390-10 MaxRGB -> Display P3 sRGB,
// 3 = B3110 156-nit HLG -> OOTF + BT.2390-10 MaxRGB -> Display P3 sRGB.
uniform float uPicoColorMode;

float picoLutU(float x) {
    return clamp(x, 0.0, 1.0) * (1023.0 / 1024.0) + (0.5 / 1024.0);
}

// Exact-endpoint piecewise quartic sRGB EOTF (0 texture fetches, 0 pow(), 10-bit exact: max err 0.084/255).
vec3 picoSrgbToLinearFast(vec3 c) {
    vec3 x = clamp(c, 0.0, 1.0);
    vec3 hi = (((-0.1075444 * x + 0.5115069) * x + 0.5675246) * x + 0.0274548) * x + 0.0010581;
    return mix(x * (1.0 / 12.92), hi, step(vec3(0.04045), x));
}

// Piecewise 5-term sqrt sRGB OETF (0 texture fetches, 0 pow(), max err 0.067/255, exact 0.0 OLED black & 1.0 white).
vec3 picoLinearToSrgbFast(vec3 lin) {
    vec3 x = clamp(lin, 0.0, 1.0);
    vec3 s1 = sqrt(x);
    vec3 s2 = sqrt(s1);
    vec3 s3 = sqrt(s2);
    vec3 hi = clamp(0.6302855 * s1 + 0.7457954 * s2 - 0.3678677 * s3 - 0.0162142 * x + 0.0080010, 0.0, 1.0);
    return mix(12.92 * x, hi, step(vec3(0.0031308), x));
}

vec3 picoBt2020LinearToP3Srgb(vec3 lin2020) {
    vec3 p3 = mat3(
         1.3435783, -0.0652975,  0.0028218,
        -0.2821797,  1.0757879, -0.0195985,
        -0.0613986, -0.0104905,  1.0167767
    ) * lin2020;
    float minC = min(p3.r, min(p3.g, p3.b));
    if (minC < 0.0) {
        float y = max(dot(p3, vec3(0.2289746, 0.6917385, 0.0792869)), 0.0);
        float w = y / max(y - minC, 1e-6);
        p3 = mix(vec3(y), p3, clamp(w, 0.0, 1.0));
    }
    return picoLinearToSrgbFast(p3);
}

vec3 picoMapInputColor(vec3 code) {
    if (uPicoColorMode < 1.5) return toSdr(code);
    vec3 v = clamp(code, 0.0, 1.0);
    if (uPicoColorMode < 2.5) {
        vec3 nits = vec3(
            texture2D(uColorLut, vec2(picoLutU(v.r), 0.25)).r,
            texture2D(uColorLut, vec2(picoLutU(v.g), 0.25)).r,
            texture2D(uColorLut, vec2(picoLutU(v.b), 0.25)).r
        );
        float maxCode = max(v.r, max(v.g, v.b));
        float gain = texture2D(uColorLut, vec2(picoLutU(maxCode), 0.25)).g;
        return picoBt2020LinearToP3Srgb(nits * gain);
    }
    vec3 scene = vec3(
        texture2D(uColorLut, vec2(picoLutU(v.r), 0.25)).a,
        texture2D(uColorLut, vec2(picoLutU(v.g), 0.25)).a,
        texture2D(uColorLut, vec2(picoLutU(v.b), 0.25)).a
    );
    float lum = clamp(dot(scene, vec3(0.2627, 0.6780, 0.0593)), 0.0, 1.0);
    float ootf = texture2D(uColorLut, vec2(picoLutU(sqrt(lum)), 0.75)).b;
    vec3 nits = scene * (ootf * 1000.0);
    float maxNits = max(nits.r, max(nits.g, nits.b));
    float gain = texture2D(uColorLut, vec2(picoLutU(sqrt(clamp(maxNits * 0.001, 0.0, 1.0))), 0.75)).g;
    return picoBt2020LinearToP3Srgb(nits * gain);
}

vec3 picoFinalizeOutputColor(vec3 rgb) {
    if (abs(uPicoColorMode - 1.0) > 0.25) return rgb;
    vec3 lin709 = picoSrgbToLinearFast(rgb);
    vec3 linP3 = mat3(
        0.8224620, 0.0331942, 0.0170826,
        0.1775380, 0.9668058, 0.0723974,
        0.0000000, 0.0000000, 0.9105200
    ) * lin709;
    return picoLinearToSrgbFast(linP3);
}
#endif

#ifndef ABPLAYER_FAST_FLAT
vec3 heldRgb(vec2 p) {
    float y = texture2D(uHeldY, p).r;
    vec2 cbcr = texture2D(uHeldUV, p).rg - vec2(0.5);
    float r = y + 1.5748 * cbcr.y;
    float b = y + 1.8556 * cbcr.x;
    float g = (y - 0.2126 * r - 0.0722 * b) * (1.0 / 0.7152);
    return clamp(vec3(r, g, b), 0.0, 1.0);
}
#endif

vec3 samplePrepass(vec2 p) {
    vec3 c = texture2D(uSrLumaTex, p).rgb;
#ifdef ABPLAYER_PICO_COLOR_LUT
    if (uPicoColorMode >= 1.5) return picoMapInputColor(c);
#endif
    return toSdr(c);
}

vec3 tap(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 p = clamp(uv, eyeMin, eyeMax);
    if (uHeldFrame > 1.5) return samplePrepass(p);
#ifndef ABPLAYER_FAST_FLAT
    if (uHeldFrame > 0.5) return heldRgb(p);
#endif
#ifdef ABPLAYER_ENABLE_DV5
    return dv5IctcpToOutput(texture2D(uTexture, (uTransform * vec4(p.x, 1.0-p.y, 0.0, 1.0)).xy).rgb);
#elif defined(ABPLAYER_PICO_COLOR_LUT)
    return picoMapInputColor(texture2D(uTexture, (uTransform * vec4(p.x, 1.0-p.y, 0.0, 1.0)).xy).rgb);
#else
    return toSdr(texture2D(uTexture, (uTransform * vec4(p.x, 1.0-p.y, 0.0, 1.0)).xy).rgb);
#endif
}

float pictureLuma(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 p = clamp(uv, eyeMin, eyeMax);
    if (uSrMode > 2.5 || uHeldFrame > 1.5)
        return dot(samplePrepass(p), vec3(0.2126, 0.7152, 0.0722));
#ifndef ABPLAYER_FAST_FLAT
    if (uHeldFrame > 0.5) return texture2D(uHeldY, p).r;
#endif
    return dot(tap(p, eyeMin, eyeMax), vec3(0.2126, 0.7152, 0.0722));
}

// BEGIN_PICTURE_SHARPEN
uniform float uPictureSharpen;
float sharpenDelta(float yc, float n, float s, float w, float e, float span) {
    // A low floor protects flat areas. Ease off at subtitles and other hard edges.
    float gain = smoothstep(0.014, 0.050, span) * (1.0 - 0.86 * smoothstep(0.31, 0.67, span));
    // One-sided steps have little detail on their flat side. Limit the halo there.
    vec4 d = abs(vec4(n, s, w, e) - yc);
    float support = max(min(d.x, d.y), min(d.z, d.w));
    float limit = min(min(0.145, span * 0.60), 0.016 + 0.90 * support);
    float detail = yc - 0.25 * (n + s + w + e);
    return clamp(2.75 * detail, -limit, limit) * gain * uPictureSharpen;
}
vec3 sharpenPicture(vec3 rgb, vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    // Keep detail visible after the compositor filters the screen into each eye.
    vec2 dx = vec2(1.8 * uTexel.x, 0.0), dy = vec2(0.0, 1.8 * uTexel.y);
    float yc = dot(rgb, vec3(0.2126, 0.7152, 0.0722));
    float n = pictureLuma(uv - dy, eyeMin, eyeMax);
    float s = pictureLuma(uv + dy, eyeMin, eyeMax);
    float w = pictureLuma(uv - dx, eyeMin, eyeMax);
    float e = pictureLuma(uv + dx, eyeMin, eyeMax);
    float lo = min(yc, min(min(n, s), min(w, e)));
    float hi = max(yc, max(max(n, s), max(w, e)));
    return clamp(rgb + vec3(sharpenDelta(yc, n, s, w, e, hi - lo)), 0.0, 1.0);
}
// END_PICTURE_SHARPEN

#ifdef ABPLAYER_PICO_COLOR_LUT
vec3 picoTapRaw(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 p = clamp(uv, eyeMin, eyeMax);
    if (uSrMode > 2.5 || uHeldFrame > 1.5) return texture2D(uSrLumaTex, p).rgb;
    return texture2D(uTexture, (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy).rgb;
}

// 1-fetch scalar display-sRGB luma estimator for HDR sharpening (Row 1 .a = PQ, Row 0 .b = HLG).
// Evaluating yc and all 4 neighbors with the same scalar map guarantees zero halo on flat saturated regions.
float picoRawToHdrLuma(vec3 raw) {
    float y = clamp(dot(raw, vec3(0.2627, 0.6780, 0.0593)), 0.0, 1.0);
    return uPicoColorMode < 2.5
        ? texture2D(uColorLut, vec2(picoLutU(y), 0.75)).a
        : texture2D(uColorLut, vec2(picoLutU(y), 0.25)).b;
}

vec3 sharpenPicoHdrPicture(vec3 rgb, float yc, vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 dx = vec2(1.8 * uTexel.x, 0.0), dy = vec2(0.0, 1.8 * uTexel.y);
    float n = picoRawToHdrLuma(picoTapRaw(uv - dy, eyeMin, eyeMax));
    float s = picoRawToHdrLuma(picoTapRaw(uv + dy, eyeMin, eyeMax));
    float w = picoRawToHdrLuma(picoTapRaw(uv - dx, eyeMin, eyeMax));
    float e = picoRawToHdrLuma(picoTapRaw(uv + dx, eyeMin, eyeMax));
    float lo = min(yc, min(min(n, s), min(w, e)));
    float hi = max(yc, max(max(n, s), max(w, e)));
    return clamp(rgb + vec3(sharpenDelta(yc, n, s, w, e, hi - lo)), 0.0, 1.0);
}
#endif

#ifdef ABPLAYER_ENABLE_CHROMA_KEY
uniform float uChromaMode;
uniform vec4 uChromaParams;

float tapAlpha(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 p = clamp(uv, eyeMin, eyeMax);
    if (uHeldFrame > 1.5) return texture2D(uSrLumaTex, p).a;
    if (uHeldFrame > 0.5) return 1.0;
    return texture2D(uTexture, (uTransform * vec4(p.x, 1.0-p.y, 0.0, 1.0)).xy).a;
}

vec4 applyChromaKey(vec3 keyRgb, vec3 outRgb, float srcAlpha) {
    if (uChromaMode < 0.5) return vec4(outRgb, 1.0);
    if (uChromaMode > 2.5) return vec4(outRgb, clamp(srcAlpha, 0.0, 1.0));
    float y = dot(keyRgb, vec3(0.2126, 0.7152, 0.0722));
    vec2 cbcr = vec2((keyRgb.b - y) * 0.53890925, (keyRgb.r - y) * 0.63500127);
    bool isBlue = uChromaMode > 1.5;
    vec2 target = isBlue ? vec2(0.5000000, -0.0458471) : vec2(-0.3854279, -0.4541529);
    float dist = length(cbcr - target);
    float tol = clamp(uChromaParams.x, 0.05, 0.60);
    // Allow shaded backing only when the key channel is more than triple both others.
    float key = isBlue ? keyRgb.b : keyRgb.g;
    float other = max(keyRgb.r, isBlue ? keyRgb.g : keyRgb.b);
    tol += min(0.06, 0.25 * tol) * smoothstep(0.0, 0.25, key - 3.0 * other);
    float sm = clamp(uChromaParams.y, 0.01, 0.30);
    float spill = clamp(uChromaParams.z, 0.0, 1.0);
    float keyAlpha = smoothstep(tol, tol + sm, dist);
    float spillMask = 1.0 - smoothstep(tol, tol + sm + 0.06, dist);
    float spillAmt = spill * spillMask;
    if (isBlue) {
        float excess = max(outRgb.b - max(outRgb.r, outRgb.g), 0.0);
        outRgb.b = clamp(outRgb.b - excess * spillAmt, 0.0, 1.0);
    } else {
        float excess = max(outRgb.g - max(outRgb.r, outRgb.b), 0.0);
        outRgb.g = clamp(outRgb.g - excess * spillAmt, 0.0, 1.0);
    }
    return vec4(outRgb, keyAlpha);
}
#endif

#ifdef ABPLAYER_ENABLE_RVM
uniform sampler2D uRvmMaskTex;
// x = threshold [0.05..0.85], y = edgeSoftness [0.02..0.45], z = foregroundBoost [0..1], w = mix [0..1]
uniform vec4 uRvmParams;
// 1.0 / maskWidth, 1.0 / maskHeight (prevents cross-eye bilinear bleed on SBS/OU VR180)
uniform vec2 uRvmMaskTexel;

float sampleRvmRawMask(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 extraInset = max(vec2(0.0), 0.5 * (uRvmMaskTexel - uTexel));
    vec2 mMin = eyeMin + extraInset;
    vec2 mMax = max(mMin, eyeMax - extraInset);
    return clamp(texture2D(uRvmMaskTex, clamp(uv, mMin, mMax)).r, 0.0, 1.0);
}

float evalRvmMatteCurve(float rawM) {
    float thr = clamp(uRvmParams.x, 0.05, 0.85);
    float soft = clamp(uRvmParams.y, 0.02, 0.45);
    float boost = clamp(uRvmParams.z, 0.0, 1.0);
    float lo = clamp(thr - soft, 0.0, 0.98);
    float hi = clamp(thr + soft, lo + 0.01, 1.0);
    float matte = smoothstep(lo, hi, rawM);
    if (boost > 0.001) {
        float p = 1.0 - 0.55 * boost;
        matte = matte <= 0.0 ? 0.0 : (matte >= 1.0 ? 1.0 : pow(matte, p));
    }
    return matte;
}

float applyRvmMattingAlpha(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    float mixW = clamp(uRvmParams.w, 0.0, 1.0);
    if (mixW <= 0.0005) return 1.0;
    float matte = evalRvmMatteCurve(sampleRvmRawMask(uv, eyeMin, eyeMax));
    return clamp(mix(1.0, matte, mixW), 0.0, 1.0);
}

// 4K RGB-guided joint bilateral silhouette snapping on the ~8-12% edge band only;
// solid interior/exterior pixels take the 1-tap fast path for minimal B3110 Adreno cost.
float sampleRvmGuidedRawMask(vec3 guideRgb, vec2 uv, vec2 eyeMin, vec2 eyeMax, out vec3 bestFgRgb, out float bestFgM) {
    float rawM = sampleRvmRawMask(uv, eyeMin, eyeMax);
    bestFgRgb = guideRgb;
    bestFgM = rawM;
    if (rawM <= 0.01 || rawM >= 0.99) {
        return rawM;
    }
    vec2 stepUv = max(uRvmMaskTexel * 0.75, uTexel * 2.0);
    vec2 offs[4];
    offs[0] = vec2(-stepUv.x, 0.0);
    offs[1] = vec2( stepUv.x, 0.0);
    offs[2] = vec2(0.0, -stepUv.y);
    offs[3] = vec2(0.0,  stepUv.y);
    float wSum = 1.0;
    float mSum = rawM;
    for (int i = 0; i < 4; i++) {
        vec2 q = clamp(uv + offs[i], eyeMin, eyeMax);
        vec3 cq = tap(q, eyeMin, eyeMax);
        float mq = sampleRvmRawMask(q, eyeMin, eyeMax);
        vec3 dc = cq - guideRgb;
        float w = 1.35 * exp(-dot(dc, dc) * 36.0);
        mSum += mq * w;
        wSum += w;
        if (mq > bestFgM) {
            bestFgM = mq;
            bestFgRgb = cq;
        }
    }
    return clamp(mSum / max(wSum, 0.001), 0.0, 1.0);
}

vec4 applyRvmMattingComposite(vec3 preSatRgb, vec3 satRgb, vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    float mixW = clamp(uRvmParams.w, 0.0, 1.0);
    if (mixW <= 0.0005) return vec4(satRgb, 1.0);
    vec3 bestFgRgb;
    float bestFgM;
    float guidedM = sampleRvmGuidedRawMask(preSatRgb, uv, eyeMin, eyeMax, bestFgRgb, bestFgM);
    float matte = evalRvmMatteCurve(guidedM);
    vec3 outRgb = satRgb;
    // Gently pull semi-transparent edge colors toward the strongest foreground neighbor to remove background halo.
    if (matte > 0.02 && matte < 0.96 && bestFgM > guidedM + 0.10) {
        float deconAmt = clamp((1.0 - matte) * smoothstep(0.10, 0.45, bestFgM - guidedM), 0.0, 0.65) * mixW;
        if (deconAmt > 0.005) {
            outRgb = mix(satRgb, applySaturation(bestFgRgb, uSaturation), deconAmt);
        }
    }
    return vec4(outRgb, clamp(mix(1.0, matte, mixW), 0.0, 1.0));
}
#endif

#ifdef ABPLAYER_ENABLE_INLINE_SGSR
float tapLuma(vec2 uv, vec2 eyeMin, vec2 eyeMax) {
    vec2 p = clamp(uv, eyeMin, eyeMax);
    if (uSrMode > 1.5 && uHeldFrame < 0.5) {
        return texture2D(uSrLumaTex, p).r;
    }
    vec3 c = tap(p, eyeMin, eyeMax);
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

// True negative-lobe Lanczos2-like polynomial (Snapdragon GSR v1 / FSR1 EASU style):
// positive peak at d=0 (+1.0), negative reconstruction lobe for 1.0 < d < 2.0, zero at d >= 2.0.
float sgsrWeight(vec2 d, float lobe) {
    float d2 = d.x * d.x + d.y * d.y;
    if (d2 >= 4.0) return 0.0;
    float win = 1.0 - 0.25 * d2;
    return (1.0 - lobe * d2) * win * win;
}

// Resolution-independent SGSR v1 negative-lobe directional upscaling + 5-tap RCAS detail boost (Hook #2).
vec3 sampleSgsr(vec2 baseUV, vec2 eyeMin, vec2 eyeMax) {
    vec2 texel = max(uTexel, vec2(1e-5));
    vec2 imgCoord = baseUV / texel - 0.5;
    vec2 baseCoord = floor(imgCoord);
    vec2 f = clamp(imgCoord - baseCoord, 0.0, 1.0);
    vec2 c00 = (baseCoord + vec2(0.5, 0.5)) * texel;

    // 4-tap bilinear core for chroma and local anti-ringing envelope
    vec3 rgb00 = tap(c00, eyeMin, eyeMax);
    vec3 rgb10 = tap(c00 + vec2(texel.x, 0.0), eyeMin, eyeMax);
    vec3 rgb01 = tap(c00 + vec2(0.0, texel.y), eyeMin, eyeMax);
    vec3 rgb11 = tap(c00 + vec2(texel.x, texel.y), eyeMin, eyeMax);

    bool useAnimeLuma = uSrMode > 1.5 && uHeldFrame < 0.5;
    float y00 = useAnimeLuma ? tapLuma(c00, eyeMin, eyeMax) : dot(rgb00, vec3(0.2126, 0.7152, 0.0722));
    float y10 = useAnimeLuma ? tapLuma(c00 + vec2(texel.x, 0.0), eyeMin, eyeMax) : dot(rgb10, vec3(0.2126, 0.7152, 0.0722));
    float y01 = useAnimeLuma ? tapLuma(c00 + vec2(0.0, texel.y), eyeMin, eyeMax) : dot(rgb01, vec3(0.2126, 0.7152, 0.0722));
    float y11 = useAnimeLuma ? tapLuma(c00 + vec2(texel.x, texel.y), eyeMin, eyeMax) : dot(rgb11, vec3(0.2126, 0.7152, 0.0722));

    // Outer 8-tap ring for directional Lanczos2 negative-lobe reconstruction + zero-extra-fetch RCAS cross
    float yT0 = tapLuma(c00 + vec2(0.0, -texel.y), eyeMin, eyeMax);
    float yT1 = tapLuma(c00 + vec2(texel.x, -texel.y), eyeMin, eyeMax);
    float yB0 = tapLuma(c00 + vec2(0.0, 2.0 * texel.y), eyeMin, eyeMax);
    float yB1 = tapLuma(c00 + vec2(texel.x, 2.0 * texel.y), eyeMin, eyeMax);
    float yL0 = tapLuma(c00 + vec2(-texel.x, 0.0), eyeMin, eyeMax);
    float yL1 = tapLuma(c00 + vec2(-texel.x, texel.y), eyeMin, eyeMax);
    float yR0 = tapLuma(c00 + vec2(2.0 * texel.x, 0.0), eyeMin, eyeMax);
    float yR1 = tapLuma(c00 + vec2(2.0 * texel.x, texel.y), eyeMin, eyeMax);

    float gx = (y10 - y00) + (y11 - y01) + 0.5 * ((yR0 - yL0) + (yR1 - yL1));
    float gy = (y01 - y00) + (y11 - y10) + 0.5 * ((yB0 - yT0) + (yB1 - yT1));
    float gLen = sqrt(gx * gx + gy * gy);
    vec2 dir = gLen > 0.002 ? vec2(-gy, gx) / gLen : vec2(1.0, 0.0);
    float edgeStrength = smoothstep(0.012, 0.16, gLen);

    // Anisotropic directional scaling: smoother along diagonal tangent, tighter across edge normal
    float aniso = mix(1.0, 0.58, edgeStrength);
    float normTight = mix(1.0, clamp(1.05 + 0.14 * uSrStrength, 1.05, 1.38), edgeStrength);
    float lobe = mix(0.82, 0.94, edgeStrength);
    vec2 nrm = vec2(-dir.y, dir.x);

    float wSum = 0.0;
    float ySum = 0.0;
    vec2 p; float w;

    p = vec2(0.0, 0.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += y00 * w; wSum += w;
    p = vec2(1.0, 0.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += y10 * w; wSum += w;
    p = vec2(0.0, 1.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += y01 * w; wSum += w;
    p = vec2(1.0, 1.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += y11 * w; wSum += w;

    p = vec2(0.0, -1.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yT0 * w; wSum += w;
    p = vec2(1.0, -1.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yT1 * w; wSum += w;
    p = vec2(0.0, 2.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yB0 * w; wSum += w;
    p = vec2(1.0, 2.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yB1 * w; wSum += w;
    p = vec2(-1.0, 0.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yL0 * w; wSum += w;
    p = vec2(-1.0, 1.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yL1 * w; wSum += w;
    p = vec2(2.0, 0.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yR0 * w; wSum += w;
    p = vec2(2.0, 1.0) - f;
    w = sgsrWeight(vec2(dot(p, dir) * aniso, dot(p, nrm) * normTight), lobe); ySum += yR1 * w; wSum += w;

    float yMin4 = min(min(y00, y10), min(y01, y11));
    float yMax4 = max(max(y00, y10), max(y01, y11));
    float span4 = yMax4 - yMin4;
    float yRecon = clamp(ySum / max(wSum, 0.25), max(0.0, yMin4 - 0.06 * span4), min(1.0, yMax4 + 0.06 * span4));

    // Exact continuous 1-texel cross built from the already-fetched 12 taps (zero extra fetches)
    float yN = mix(mix(yT0, yT1, f.x), mix(y00, y10, f.x), f.y);
    float yS = mix(mix(y01, y11, f.x), mix(yB0, yB1, f.x), f.y);
    float yW = mix(mix(yL0, y00, f.x), mix(yL1, y01, f.x), f.y);
    float yE = mix(mix(y10, yR0, f.x), mix(y11, yR1, f.x), f.y);

    // Robust Contrast-Adaptive Sharpening (FSR1 RCAS style) with compressed-video noise floor gate
    float mn5 = min(yRecon, min(min(yN, yS), min(yW, yE)));
    float mx5 = max(yRecon, max(max(yN, yS), max(yW, yE)));
    float localRange = mx5 - mn5;
    float noiseGate = smoothstep(0.014, 0.055, localRange);
    float limMin = -mn5 / max(4.0 * mx5, 1e-4);
    float limMax = -(1.0 - mx5) / max(4.0 * (1.0 - mn5), 1e-4);
    float rcasLobe = max(-0.155, min(0.0, max(limMin, limMax)));
    float sharpGain = clamp(uSrStrength * 0.45, 0.0, 1.0);
    float wRcas = rcasLobe * sharpGain * noiseGate;
    float ySharp = (yRecon + wRcas * (yN + yS + yW + yE)) / max(1.0 + 4.0 * wRcas, 0.25);
    float yFinal = clamp(ySharp, max(0.0, mn5 - 0.045), min(1.0, mx5 + 0.045));
    yFinal += sharpenDelta(yRecon, yN, yS, yW, yE, localRange);

    vec3 bilinearRgb = mix(mix(rgb00, rgb10, f.x), mix(rgb01, rgb11, f.x), f.y);
    float yBil = dot(bilinearRgb, vec3(0.2126, 0.7152, 0.0722));
    // Apply reconstructed & sharpened luma delta cleanly without clamping back to the blurry 2x2 OES box
    return clamp(bilinearRgb + vec3(yFinal - yBil), 0.0, 1.0);
}
#endif

#ifndef ABPLAYER_FAST_FLAT
vec3 blurred(vec3 centre, vec2 baseUV, vec2 eyeMin, vec2 eyeMax, vec2 scale) {
    vec2 d0 = vec2(0.95, 0.0) * scale;
    vec2 d1 = vec2(0.475, 0.823) * scale;
    vec2 d2 = vec2(-0.475, 0.823) * scale;
    return centre * 0.28
        + 0.12 * (tap(baseUV + d0, eyeMin, eyeMax) + tap(baseUV - d0, eyeMin, eyeMax)
                + tap(baseUV + d1, eyeMin, eyeMax) + tap(baseUV - d1, eyeMin, eyeMax)
                + tap(baseUV + d2, eyeMin, eyeMax) + tap(baseUV - d2, eyeMin, eyeMax));
}

// Sculpted optical lens wave front (screen-space symmetric: zero false stereo disparity).
//   depth     scales the per-eye shift (uCrop) of this pixel
//   blend     weights the mono eye (0) against the pixel's own eye (1)
//   aura      soft trailing atmospheric glow behind the lens edge
//   crest     razor-sharp specular lens highlight & chromatic dispersion mask
//   radialDir normalized screen-space wave normal (for radial chromatic split)
// Returns the ripple + spatial-pop UV displacement to subtract from sampleUV.
vec2 depthWave(vec2 eyeUV, out float depth, out float blend, out float aura, out float crest, out vec2 radialDir) {
    float phase = 1.0 - clamp(uFlatten, 0.0, 1.0);
    float smoothP = phase * phase * (3.0 - 2.0 * phase);
    float invP = 1.0 - phase;
    float cubicOut = 1.0 - invP * invP * invP;
    float eased = mix(smoothP, cubicOut, 0.35);

    vec2 origin = vec2(0.5) + uFxOriginOffset;
    vec2 k = vec2(uAspectRatio, 1.0 - FX_SHAPE);
    vec2 q = (eyeUV - origin) * k;
    float r = length(q);
    radialDir = q / max(r, 0.0001);

    float band = max(FX_BAND, 0.02);
    float front = eased * (length((abs(origin - 0.5) + 0.5) * k) + band);
    float x = clamp((front - r) / band, 0.0, 1.0);

    depth = x * x * (3.0 - 2.0 * x);
    blend = smoothstep(0.22, 0.68, x);

    float bell = 4.0 * x * (1.0 - x);
    float fadeIn = smoothstep(0.0, 0.45 * band, front);
    float cPos = (x - 0.24) / 0.068;
    float sharpCrest = exp(-cPos * cPos) * min(12.0 * bell, 1.0);
    crest = fadeIn * sharpCrest;
    aura = fadeIn * bell * bell;

    float centerFade = smoothstep(0.0, 0.38 * band, r);
    float ripple = sin(6.28318530718 * x) * bell * centerFade;
    float pop = -FX_POP * bell * centerFade;
    return radialDir * (FX_REFRACT * ripple + pop) / vec2(uAspectRatio, 1.0);
}
#endif

void main() {
    // PICO may share a full-width mono frame. Stereo compositor frames are SBS.
    // Lighting and Unity mesh output retain the source's packing.
    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) :
                   uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5);
#ifndef ABPLAYER_FAST_FLAT
    bool lighting = uOutput > 1.5;
    bool monoFullRgb = uOutput > 3.5;
    bool fullFrame = monoFullRgb || (!lighting && uSharedMono > 0.5) || (uOutput < 0.5 && uMonoHalf > 0.5);
    // EGL writes OpenGL bottom (vTexCoord.y = 1) to AHardwareBuffer row 0,
    // while Unity Vulkan CreateExternalTexture samples row 0 at uv.y = 1 (top).
    vec2 uv = lighting ? vec2(vTexCoord.x, 1.0-vTexCoord.y) : vTexCoord;
    float eye = fullFrame ? 0.0 :
                lighting ? (uLayout < 1.5 ? step(0.5, uv.x) : step(0.5, uv.y))
                         : step(0.5, vTexCoord.x);
    vec2 dstEyeMin = (1.0-eyeSize) * eye;
    vec2 eyeUV = fullFrame ? uv :
                 lighting ? (uv-dstEyeMin)/eyeSize : vec2(fract(vTexCoord.x*2.0), vTexCoord.y);
    bool singleEye = uFlatten >= 1.0 && uLayout > 0.5;
    if (singleEye) eye = FX_MONO_EYE;
    float srcEye = (uLayout > 0.5 && uEyeSwap > 0.5) ? (1.0 - eye) : eye;
    vec2 eyeMin = (1.0-eyeSize) * srcEye;
    bool isPanoOutput = uOutput > 0.5 && uOutput < 1.5;
    float crop = singleEye ? 0.0 : (isPanoOutput ? uPanoDisparity : (uOutput > 0.5 ? 0.0 : uCrop));
    bool outwardMean = uOutput < 0.5 && uOutwardPad > 0.5 && uFeatherWidth > 0.002;
    vec2 sampleUV = eyeUV;
    float panoEdgeAlpha = 1.0;
    if (isPanoOutput) {
        float zoom = clamp(uPanoZoom > 0.01 ? uPanoZoom : 1.0, 0.55, 2.0);
        float longitude = uPreviewMode > 1.5 ? 6.28318530718 : 3.14159265359;
        float theta = (eyeUV.x - 0.5) * longitude;
        float phi = (0.5 - eyeUV.y) * 3.14159265359;
        float cosPhi = cos(phi);
        vec3 v = vec3(sin(theta) * cosPhi, sin(phi), cos(theta) * cosPhi);
        vec3 q = v;
        if (abs(zoom - 1.0) > 0.0005) {
            // Exact 3D ray-sphere intersection for a unit projection sphere translated
            // along the viewing axis by d = 1/zoom - 1 (matches DeoVR / HereSphere / AVM dome distance).
            float d = (1.0 / zoom) - 1.0;
            float dv = d * v.z;
            float disc = max(dv * dv + (1.0 - d * d), 0.0);
            float t = dv + sqrt(disc);
            q = normalize(t * v - vec3(0.0, 0.0, d));
            float srcTheta = (abs(q.x) + abs(q.z)) > 0.00001 ? atan(q.x, q.z) : theta;
            float srcPhi = asin(clamp(q.y, -1.0, 1.0));
            sampleUV = vec2(0.5 + srcTheta / longitude, 0.5 - srcPhi / 3.14159265359);
        }
        if (uPreviewMode <= 1.5) {
            float outRim = smoothstep(0.0, 0.30, asin(clamp(v.z, 0.0, 1.0)));
            float srcRim = q.z <= 0.0 ? 0.0 : smoothstep(0.0, 0.10, asin(clamp(q.z, 0.0, 1.0)));
            panoEdgeAlpha = min(outRim, srcRim);
        }
    }
    if (uPreviewMode > 0.5 && uOutput != 1.0 && uOutput < 2.5) sampleUV = previewUV(eyeUV);
    bool wave = uOutput < 0.5 && uLayout > 0.5 && uFlatten > 0.0005 && !singleEye;
    float depth = 1.0;
    float blend = 1.0;
    float aura = 0.0;
    float crest = 0.0;
    vec2 radialDir = vec2(0.0);
    if (wave) sampleUV -= depthWave(eyeUV, depth, blend, aura, crest, radialDir);
    if (uLayout > 0.5 && !monoFullRgb) sampleUV.x += (0.5-eye)*crop*depth;
    if ((isPanoOutput || (uPreviewMode > 0.5 && uOutput != 1.0 && uOutput < 2.5)) && uLayout > 0.5 && !singleEye)
        sampleUV.y += (0.5 - eye) * uPanoVerticalOffset;
    // Wrap inside the selected 360 eye, before SBS/OU packing and the texel inset.
    if (uPicoPanoWrap > 0.5) sampleUV.x = fract(sampleUV.x);
    bool hasEdgeSafeRgb = false;
    vec3 edgeSafeRgb = vec3(0.0);
    if (uOnDevice3D > 0.5 && uOutput < 0.5 && uLayout < 0.5) {
        float cutGuard = texture2D(uCutGuardTex, eyeUV).r;
        float mixFactor = clamp(uDepthMix * cutGuard, 0.0, 1.0);
        if (mixFactor > 0.0005) {
            vec2 wSize = max(uWarpTexSize, vec2(1.0));
            vec2 invW = 1.0 / wSize;
            vec2 wCoord = eyeUV * wSize - 0.5;
            vec2 wBase = floor(wCoord);
            vec2 wf = clamp(wCoord - wBase, 0.0, 1.0);
            vec2 u00 = clamp((wBase + vec2(0.5, 0.5)) * invW, vec2(0.0), vec2(1.0));
            vec2 u10 = clamp((wBase + vec2(1.5, 0.5)) * invW, vec2(0.0), vec2(1.0));
            vec2 u01 = clamp((wBase + vec2(0.5, 1.5)) * invW, vec2(0.0), vec2(1.0));
            vec2 u11 = clamp((wBase + vec2(1.5, 1.5)) * invW, vec2(0.0), vec2(1.0));
            vec2 lr00 = texture2D(uWarpMapTex, u00).rg * uWarpScale + uWarpBias;
            vec2 lr10 = texture2D(uWarpMapTex, u10).rg * uWarpScale + uWarpBias;
            vec2 lr01 = texture2D(uWarpMapTex, u01).rg * uWarpScale + uWarpBias;
            vec2 lr11 = texture2D(uWarpMapTex, u11).rg * uWarpScale + uWarpBias;
            float o00 = eye < 0.5 ? lr00.x : lr00.y;
            float o10 = eye < 0.5 ? lr10.x : lr10.y;
            float o01 = eye < 0.5 ? lr01.x : lr01.y;
            float o11 = eye < 0.5 ? lr11.x : lr11.y;
            float oMin = min(min(o00, o10), min(o01, o11));
            float oMax = max(max(o00, o10), max(o01, o11));
            if ((oMax - oMin) > 0.0022) {
                // Discontinuity-aware color-level AA strictly on ~2% occlusion cliff pixels:
                // blends COLOR of the two depth sides instead of interpolating UV across the jump.
                float mid = 0.5 * (oMin + oMax);
                float w00 = (1.0 - wf.x) * (1.0 - wf.y);
                float w10 = wf.x * (1.0 - wf.y);
                float w01 = (1.0 - wf.x) * wf.y;
                float w11 = wf.x * wf.y;
                float m00 = o00 <= mid ? 1.0 : 0.0;
                float m10 = o10 <= mid ? 1.0 : 0.0;
                float m01 = o01 <= mid ? 1.0 : 0.0;
                float m11 = o11 <= mid ? 1.0 : 0.0;
                float wA00 = w00 * m00; float wA10 = w10 * m10; float wA01 = w01 * m01; float wA11 = w11 * m11;
                float wA = wA00 + wA10 + wA01 + wA11;
                float offA = (o00 * wA00 + o10 * wA10 + o01 * wA01 + o11 * wA11) / max(wA, 1e-5);
                float wB00 = w00 - wA00; float wB10 = w10 - wA10; float wB01 = w01 - wA01; float wB11 = w11 - wA11;
                float wB = wB00 + wB10 + wB01 + wB11;
                float offB = (o00 * wB00 + o10 * wB10 + o01 * wB01 + o11 * wB11) / max(wB, 1e-5);
                vec2 cMin = 0.5 * uTexel;
                vec2 cMax = vec2(1.0) - 0.5 * uTexel;
                vec3 colA = tap(vec2(clamp(eyeUV.x + offA * mixFactor, 0.0, 1.0), eyeUV.y), cMin, cMax);
                vec3 colB = tap(vec2(clamp(eyeUV.x + offB * mixFactor, 0.0, 1.0), eyeUV.y), cMin, cMax);
                edgeSafeRgb = colA * wA + colB * wB;
                hasEdgeSafeRgb = true;
                sampleUV.x = clamp(eyeUV.x + offA * mixFactor, 0.0, 1.0);
            } else {
                float off = mix(mix(o00, o10, wf.x), mix(o01, o11, wf.x), wf.y);
                sampleUV.x = clamp(eyeUV.x + off * mixFactor, 0.0, 1.0);
            }
        }
    }
    vec2 baseUV = eyeMin + clamp(sampleUV, 0.0, 1.0) * eyeSize;
    float pulse = clamp(uSyncPulse, 0.0, 1.0);
    // Never inject sparse 6-tap blur during 2D<->3D sync pulse: a wide single-ring kernel
    // splits sharp text and vertical edges into multiple overlapping ghost copies.
    float radius = max(uBlurStrength, 0.0);
    vec2 eyeMax = eyeMin + eyeSize;
    eyeMin += 0.5 * uTexel;
    eyeMax -= 0.5 * uTexel;
    // PICO lighting-only thumbnail. Stagger the footprint along both axes
    // to avoid missing a thin horizontal or vertical light on alternate
    // frames. Quantise to texel centres before averaging bright/dark pixels.
    if (uLightFootprint.x > 0.0) {
        vec2 phase = fract(gl_FragCoord.yx * vec2(.40625, .59375));
        vec2 p = baseUV + (phase-.5)*uLightFootprint;
        vec2 q = baseUV + (fract(phase+.5)-.5)*uLightFootprint;
        vec2 down = step(1.5*uTexel,uLightFootprint);
        p = mix(baseUV,(floor(p/uTexel)+.5)*uTexel,down);
        q = mix(baseUV,(floor(q/uTexel)+.5)*uTexel,down);
        vec3 a = tap(p,eyeMin,eyeMax), b = tap(q,eyeMin,eyeMax);
        vec3 m = .5*(a+b), d = .5*(a-b);
        // Approximate the sRGB code for the mean radiance. Equal taps are exact.
        gl_FragColor = vec4(sqrt(m*m+(1.0+.32*m)*d*d),1.0);
        return;
    }
    bool usePrepassRgb = uSrMode > 2.5 && (uHeldFrame < 0.5 || uHeldFrame > 1.5);
    bool useSrPass = uOutput < 0.5 && uSrMode > 0.5 && radius <= 0.0001 && !wave && !hasEdgeSafeRgb;
#ifdef ABPLAYER_ENABLE_INLINE_SGSR
    vec3 rgb = hasEdgeSafeRgb ? edgeSafeRgb :
               (useSrPass && usePrepassRgb) ? samplePrepass(clamp(baseUV, eyeMin, eyeMax)) :
               useSrPass ? sampleSgsr(baseUV, eyeMin, eyeMax) :
               tap(baseUV, eyeMin, eyeMax);
#else
    vec3 rgb = hasEdgeSafeRgb ? edgeSafeRgb :
               (useSrPass && usePrepassRgb) ? samplePrepass(clamp(baseUV, eyeMin, eyeMax)) :
               tap(baseUV, eyeMin, eyeMax);
#endif
    if (uPictureSharpen > 0.0 && !hasEdgeSafeRgb && !wave && (!useSrPass || usePrepassRgb))
#ifdef ABPLAYER_PICO_COLOR_LUT
        rgb = uPicoColorMode >= 1.5
            ? sharpenPicoHdrPicture(rgb, picoRawToHdrLuma(picoTapRaw(baseUV, eyeMin, eyeMax)), baseUV, eyeMin, eyeMax)
            : sharpenPicture(rgb, baseUV, eyeMin, eyeMax);
#else
        rgb = sharpenPicture(rgb, baseUV, eyeMin, eyeMax);
#endif
    if (lighting) {
#ifdef ABPLAYER_ENABLE_CHROMA_KEY
        if (uOutput < 2.5) {
            float srcA = uChromaMode > 2.5 ? tapAlpha(baseUV, eyeMin, eyeMax) : 1.0;
            vec4 ck = applyChromaKey(rgb, rgb, srcA);
#ifdef ABPLAYER_PICO_COLOR_LUT
            ck.rgb = picoFinalizeOutputColor(ck.rgb);
#endif
            gl_FragColor = ck;
        } else {
            vec3 outRgb = rgb;
#ifdef ABPLAYER_PICO_COLOR_LUT
            outRgb = picoFinalizeOutputColor(outRgb);
#endif
            gl_FragColor = vec4(outRgb, uChromaMode > 2.5 ? tapAlpha(baseUV, eyeMin, eyeMax) : 1.0);
        }
#elif defined(ABPLAYER_ENABLE_RVM)
        if (uOutput < 2.5) {
            vec3 outRgb = rgb;
#ifdef ABPLAYER_PICO_COLOR_LUT
            outRgb = picoFinalizeOutputColor(outRgb);
#endif
            gl_FragColor = vec4(outRgb, applyRvmMattingAlpha(baseUV, eyeMin, eyeMax));
        } else {
            // Output 3 (PICO Vulkan Panorama AHB): carry frame-exact RGB-guided raw mask in .a so
            // PicoPanorama.shader evaluates the user threshold/softness/boost curve once without double-curving.
            vec3 unusedFgRgb;
            float unusedFgM;
            float guidedRaw = sampleRvmGuidedRawMask(rgb, baseUV, eyeMin, eyeMax, unusedFgRgb, unusedFgM);
            vec3 outRgb = rgb;
#ifdef ABPLAYER_PICO_COLOR_LUT
            outRgb = picoFinalizeOutputColor(outRgb);
#endif
            gl_FragColor = vec4(outRgb, guidedRaw);
        }
#else
        vec3 outRgb = rgb;
#ifdef ABPLAYER_PICO_COLOR_LUT
        outRgb = picoFinalizeOutputColor(outRgb);
#endif
        gl_FragColor = vec4(outRgb, 1.0);
#endif
        return;
    }
    if (uOutput > 0.5) {
#ifdef ABPLAYER_ENABLE_CHROMA_KEY
        vec3 preSatRgb = rgb;
        rgb = applySaturation(rgb, uSaturation);
        float srcA = uChromaMode > 2.5 ? tapAlpha(baseUV, eyeMin, eyeMax) : 1.0;
        vec4 ck = applyChromaKey(preSatRgb, rgb, srcA);
        rgb = ck.rgb;
        panoEdgeAlpha *= ck.a;
#elif defined(ABPLAYER_ENABLE_RVM)
        vec3 preSatRgb = rgb;
        rgb = applySaturation(rgb, uSaturation);
        vec4 rvm = applyRvmMattingComposite(preSatRgb, rgb, baseUV, eyeMin, eyeMax);
        rgb = rvm.rgb;
        panoEdgeAlpha *= rvm.a;
#else
        rgb = applySaturation(rgb, uSaturation);
#endif
#ifdef ABPLAYER_PICO_COLOR_LUT
        rgb = picoFinalizeOutputColor(rgb);
#endif
        gl_FragColor = vec4(panoEdgeAlpha > 0.001 ? rgb : vec3(0.0), panoEdgeAlpha);
        return;
    }
    // Aspect-corrected isotropic blur footprint in single-eye texture coordinates.
    vec2 blurScale = radius * eyeSize * vec2(1.0 / max(uAspectRatio, 0.5), 1.0);
    if (radius > 0.0001) rgb = blurred(rgb, baseUV, eyeMin, eyeMax, blurScale);
    float band = uTransition < 0.999 ? (1.0 - smoothstep(0.0, 0.16, abs(eyeUV.x - mix(-0.2, 1.2, uTransition)))) : 0.0;
    if (wave) {
        // Subtle prismatic lens dispersion ONLY along the thin wave crest (~8% of pixels).
        float chromaAmt = FX_CHROMA * crest;
        vec2 cOff = radialDir * chromaAmt / vec2(uAspectRatio, 1.0) * eyeSize;
        if (chromaAmt > 0.00025) {
            rgb.r = tap(baseUV + cOff, eyeMin, eyeMax).r;
            rgb.b = tap(baseUV - cOff, eyeMin, eyeMax).b;
        }
        // Skip redundant mono sampling on the eye that IS FX_MONO_EYE (saves 50% bandwidth + 7-tap blur).
        if (abs(FX_MONO_EYE - eye) > 0.5 && blend < 0.999) {
            float monoSrcEye = (uLayout > 0.5 && uEyeSwap > 0.5) ? (1.0 - FX_MONO_EYE) : FX_MONO_EYE;
            vec2 toMono = (1.0 - eyeSize) * (monoSrcEye - srcEye);
            vec2 monoUV = baseUV + toMono;
            vec2 monoMin = eyeMin + toMono;
            vec2 monoMax = eyeMax + toMono;
            vec3 mono = tap(monoUV, monoMin, monoMax);
            if (radius > 0.0001) mono = blurred(mono, monoUV, monoMin, monoMax, blurScale);
            if (chromaAmt > 0.00025) {
                mono.r = tap(monoUV + cOff, monoMin, monoMax).r;
                mono.b = tap(monoUV - cOff, monoMin, monoMax).b;
            }
            rgb = mix(mono, rgb, blend);
        }
    }
#if defined(ABPLAYER_ENABLE_CHROMA_KEY) || defined(ABPLAYER_ENABLE_RVM)
    vec3 preSatRgb = rgb;
#endif
    rgb = applySaturation(rgb, uSaturation);
    if (wave) {
        // Translucent screen-blended optical caustic: delicate glass filament + cool prism aura, never chalky white.
        vec3 auraCol = mix(FX_TINT, vec3(0.40, 0.56, 1.00), 0.38);
        vec3 crestCol = mix(FX_TINT, vec3(0.95, 0.99, 1.00), 0.42);
        vec3 sheen = auraCol * (0.45 * aura) + crestCol * (0.95 * crest);
        rgb = clamp(rgb + sheen * (1.0 - 0.28 * rgb) * FX_GLOW, 0.0, 1.0);
        band = 0.0;
    }
    rgb *= (1.0 - 0.06 * pulse);
    if (pulse > 0.001) {
        vec2 q = (eyeUV - 0.5) * vec2(uAspectRatio, 1.0);
        float r = length(q);
        float maxR = 0.5 * length(vec2(uAspectRatio, 1.0)) + 0.25;
        float x = clamp((uSyncWave * maxR - r) / 0.22, 0.0, 1.0);
        float d = (x - 0.5) / 0.11;
        float crest = exp(-(d * d)) * pulse;
        rgb = clamp(rgb + FX_TINT * 0.16 * crest, 0.0, 1.0);
    }
    float outA = uFeatherWidth <= 0.0
        ? (uCornerRNorm > 0.001 ? cleanRoundedCornerAlpha(eyeUV, uLayout > 0.5 ? crop : 0.0) : 1.0)
        : (outwardMean ? outwardMeanVideoAlpha(eyeUV, crop) : videoAlpha(eyeUV, crop));
#ifdef ABPLAYER_ENABLE_CHROMA_KEY
    vec3 finalRgb = mix(rgb, vec3(1.0), 0.075 * band);
    float srcA = uChromaMode > 2.5 ? tapAlpha(baseUV, eyeMin, eyeMax) : 1.0;
    vec4 ck = applyChromaKey(preSatRgb, finalRgb, srcA);
    // The projection lets through V+(1-V)*T. Reserve exactly V of that
    // for video, even when the ambient control extinguishes the room,
    // then apply linear chroma-key coverage so semi-transparent edges
    // never nonlinearly inflate when T < 1.
    outA /= max(0.00001, outA + (1.0 - outA) * uRoomTransmission);
    outA *= ck.a;
#ifdef ABPLAYER_PICO_COLOR_LUT
    ck.rgb = picoFinalizeOutputColor(ck.rgb);
#endif
    gl_FragColor = vec4(ck.rgb, outA);
#elif defined(ABPLAYER_ENABLE_RVM)
    vec3 finalRgb = mix(rgb, vec3(1.0), 0.075 * band);
    vec4 rvm = applyRvmMattingComposite(preSatRgb, finalRgb, baseUV, eyeMin, eyeMax);
    outA /= max(0.00001, outA + (1.0 - outA) * uRoomTransmission);
    outA *= rvm.a;
#ifdef ABPLAYER_PICO_COLOR_LUT
    rvm.rgb = picoFinalizeOutputColor(rvm.rgb);
#endif
    gl_FragColor = vec4(rvm.rgb, outA);
#else
    // The projection lets through V+(1-V)*T. Reserve exactly V of that
    // for video, even when the ambient control extinguishes the room.
    outA /= max(0.00001, outA + (1.0-outA)*uRoomTransmission);
    vec3 finalRgb = mix(rgb, vec3(1.0), 0.075 * band);
#ifdef ABPLAYER_PICO_COLOR_LUT
    finalRgb = picoFinalizeOutputColor(finalRgb);
#endif
    gl_FragColor = vec4(finalRgb, outA);
#endif
#else
    bool fullFrame = (uSharedMono > 0.5) || (uMonoHalf > 0.5);
    float eye = fullFrame ? 0.0 : step(0.5, vTexCoord.x);
    vec2 eyeUV = fullFrame ? vTexCoord : vec2(fract(vTexCoord.x * 2.0), vTexCoord.y);
    bool singleEye = uFlatten >= 1.0 && uLayout > 0.5;
    if (singleEye) eye = FX_MONO_EYE;
    float srcEye = (uLayout > 0.5 && uEyeSwap > 0.5) ? (1.0 - eye) : eye;
    vec2 eyeMin = (1.0 - eyeSize) * srcEye;
    float crop = singleEye ? 0.0 : uCrop;
    bool outwardMean = uOutwardPad > 0.5 && uFeatherWidth > 0.002;
    vec2 sampleUV = eyeUV;
    if (uLayout > 0.5) sampleUV.x += (0.5 - eye) * crop;
    vec2 baseUV = eyeMin + clamp(sampleUV, 0.0, 1.0) * eyeSize;
    vec2 eyeMax = eyeMin + eyeSize;
    eyeMin += 0.5 * uTexel;
    eyeMax -= 0.5 * uTexel;
#ifdef ABPLAYER_PICO_COLOR_LUT
    vec3 rgb;
    if (uPicoColorMode >= 1.5) {
        vec3 rawC = picoTapRaw(baseUV, eyeMin, eyeMax);
        rgb = picoMapInputColor(rawC);
        if (uPictureSharpen > 0.0)
            rgb = sharpenPicoHdrPicture(rgb, picoRawToHdrLuma(rawC), baseUV, eyeMin, eyeMax);
    } else {
        rgb = uSrMode > 2.5
            ? samplePrepass(clamp(baseUV, eyeMin, eyeMax))
            : tap(baseUV, eyeMin, eyeMax);
        if (uPictureSharpen > 0.0) rgb = sharpenPicture(rgb, baseUV, eyeMin, eyeMax);
    }
#else
    vec3 rgb = uSrMode > 2.5
        ? samplePrepass(clamp(baseUV, eyeMin, eyeMax))
        : tap(baseUV, eyeMin, eyeMax);
    if (uPictureSharpen > 0.0) rgb = sharpenPicture(rgb, baseUV, eyeMin, eyeMax);
#endif
    rgb = applySaturation(rgb, uSaturation);
#ifdef ABPLAYER_PICO_COLOR_LUT
    rgb = picoFinalizeOutputColor(rgb);
#endif
    float outA = uFeatherWidth <= 0.0
        ? (uCornerRNorm > 0.001 ? cleanRoundedCornerAlpha(eyeUV, uLayout > 0.5 ? crop : 0.0) : 1.0)
        : (outwardMean ? outwardMeanVideoAlpha(eyeUV, crop) : videoAlpha(eyeUV, crop));
    outA /= max(0.00001, outA + (1.0 - outA) * uRoomTransmission);
    gl_FragColor = vec4(rgb, outA);
#endif
}
