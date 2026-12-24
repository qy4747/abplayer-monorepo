#ifndef ABPLAYER_ONDEVICE_3D_INCLUDED
#define ABPLAYER_ONDEVICE_3D_INCLUDED

#include "UnityCG.cginc"

// On-device single-pass stereo RGBD relief warp (matches Tools/Wave3/audit_ondevice_3d.py v4).
// Eliminates naive 1-tap foreground slicing and disocclusion rubber-sheet ghosting while
// keeping strictly zero vertical disparity and rounded-corner feather parity with FlatVideo.frag.
sampler2D _DepthTex;
float _OnDevice3D;
float _DepthStrength;
float _DepthConvergence;
float _DepthContrast;
float _DepthMix;
float _SourceIsGamma;
float _StereoEyeOverride;

float _ScreenAspect;
float _CornerRNorm;
float _FeatherWidth;
float _Immersive;
float _SliderValue;
float _RelightBlend;
float _OutwardFeatherMode;
float _VirtualEnvFeather;

float ABPlayerResolveEye(float stereoEyeIndex)
{
    return _StereoEyeOverride >= -0.5 ? step(0.5, _StereoEyeOverride) : stereoEyeIndex;
}

float ABPlayerSampleDepth(float2 uv)
{
    float d = tex2Dlod(_DepthTex, float4(uv, 0.0, 0.0)).r;
    float contrast = _DepthContrast > 0.01 ? clamp(_DepthContrast, 0.5, 1.6) : 1.0;
    return saturate(0.5 + (d - 0.5) * contrast);
}

// Visibility-ordered 1D epipolar relief search along [u_out + offLo, u_out + offHi].
// Near objects (d > conv) shift RIGHT in Left eye (eye=0) and LEFT in Right eye (eye=1).
float2 ABPlayerOnDevice3DWarpUV(float2 uv, float eye)
{
    float strength = clamp(_DepthStrength, 0.0, 0.05) * saturate(_DepthMix);
    if (strength <= 0.0001) return uv;

    float conv = clamp(_DepthConvergence, 0.1, 0.9);
    float eyeSign = eye < 0.5 ? -1.0 : 1.0;
    float halfStr = 0.5 * strength;

    float boundA = eyeSign * halfStr * (0.0 - conv);
    float boundB = eyeSign * halfStr * (1.0 - conv);
    float offLo = min(boundA, boundB);
    float offHi = max(boundA, boundB);

    #define ABPLAYER_RELIEF_STEPS 16
    float stepDu = (offHi - offLo) / 16.0;
    float hitTol = 0.55 * stepDu;

    float prevUs = saturate(uv.x + offLo);
    float prevD = ABPlayerSampleDepth(float2(prevUs, uv.y));
    float prevF = (prevUs - eyeSign * halfStr * (prevD - conv)) - uv.x;

    float currUs = prevUs;
    float currD = prevD;
    float currF = prevF;

    float bestCrossU = uv.x;
    float bestCrossD = -1.0;
    float hasCross = 0.0;

    float bestDirectU = uv.x;
    float bestDirectD = -1.0;
    float hasDirect = 0.0;

    [unroll]
    for (int i = 0; i <= ABPLAYER_RELIEF_STEPS; i++)
    {
        float nextUs = currUs;
        float nextD = currD;
        float nextF = currF;
        if (i < ABPLAYER_RELIEF_STEPS)
        {
            float tNext = float(i + 1) / 16.0;
            nextUs = saturate(uv.x + offLo + (offHi - offLo) * tNext);
            nextD = ABPlayerSampleDepth(float2(nextUs, uv.y));
            nextF = (nextUs - eyeSign * halfStr * (nextD - conv)) - uv.x;
        }

        float slopeL = i > 0 ? abs(currD - prevD) : 0.0;
        float slopeR = i < ABPLAYER_RELIEF_STEPS ? abs(nextD - currD) : 0.0;
        float maxSideSlope = max(slopeL, slopeR);

        if (abs(currF) <= hitTol && maxSideSlope < 0.05 && currD > bestDirectD)
        {
            bestDirectD = currD;
            bestDirectU = saturate(currUs - currF);
            hasDirect = 1.0;
        }

        if (i > 0)
        {
            float du = max(currUs - prevUs, 1e-6);
            float df = currF - prevF;
            float stretch = df / du;
            if (prevF <= 0.0 && currF >= 0.0 && stretch < 1.85)
            {
                float alpha = saturate(-prevF / max(df, 1e-6));
                float crossU = lerp(prevUs, currUs, alpha);
                float crossD = lerp(prevD, currD, alpha);
                if (crossD > bestCrossD)
                {
                    bestCrossD = crossD;
                    bestCrossU = crossU;
                    hasCross = 1.0;
                }
            }
        }

        prevUs = currUs;
        prevD = currD;
        prevF = currF;
        currUs = nextUs;
        currD = nextD;
        currF = nextF;
    }
    #undef ABPLAYER_RELIEF_STEPS

    // Constant clean-background parallel shift for disoccluded strips (dU/dx=1, dU/dy=0):
    // mathematically strictly outside any foreground silhouette with zero depth-noise shredding.
    float bgOff = eyeSign < 0.0 ? (offLo - 0.0012) : (offHi + 0.0012);
    float finalU = saturate(uv.x + bgOff);
    if (hasCross > 0.5)
        finalU = (hasDirect > 0.5 && bestDirectD > bestCrossD + 0.06) ? bestDirectU : bestCrossU;
    else if (hasDirect > 0.5)
        finalU = bestDirectU;
    return float2(saturate(finalU), uv.y);
}

#if defined(ABP_PICO_ROOM_MESH)
#include "PicoFeather.cginc"
#endif
// Mirrors FlatVideo.frag::videoAlpha so the screen mesh inherits identical rounded corners
// and ambient-glow feathering when replacing the flat OVROverlay in On-Device 3D mode.
float ABPlayerFlatMeshCornerAlpha(float2 eyeUV)
{
    if (_CornerRNorm <= 0.0001) return 1.0;
    float aspect = max(_ScreenAspect, 0.005);
    float halfMaskWidth = 0.5 * aspect;
    float nx = (eyeUV.x - 0.5) * aspect;
    float ny = eyeUV.y - 0.5;
    if (_FeatherWidth <= 0.0001)
    {
        float rClean = clamp(_CornerRNorm, 0.001, min(halfMaskWidth, 0.5) * 0.45);
        float2 qClean = abs(float2(nx, ny)) - float2(halfMaskWidth - rClean, 0.5 - rClean);
        float dClean = length(max(qClean, 0.0)) + min(max(qClean.x, qClean.y), 0.0) - rClean;
        // Keep alpha=0 strictly inside the mesh quad with pixel-adaptive AA so tilted 2D quads never shimmer.
        const float safeInset = 0.003;
        float aa = max(0.0045, fwidth(dClean) * 1.5);
        return 1.0 - smoothstep(-(safeInset + aa), -safeInset, dClean);
    }
    if (_VirtualEnvFeather > 0.5)
    {
        // Unified virtual-environment feathering (identical to EnvironmentScreenHole::ComputeGeomMask
        // and PhotoEnvironmentSkirt): Euclidean rounded-rect SDF + safeInset + pure quartic curve.
        float rEnv = clamp(_CornerRNorm, 0.002, min(halfMaskWidth, 0.5) * 0.95);
        float2 qEnv = abs(float2(nx, ny)) - float2(halfMaskWidth - rEnv, 0.5 - rEnv);
        float dEnv = length(max(qEnv, 0.0)) + min(max(qEnv.x, qEnv.y), 0.0) - rEnv;
        const float safeInset = 0.0025;
        if (dEnv >= -safeInset) return 0.0;
        float fEnv = max(_FeatherWidth, 0.008);
        float gEnv = 1.0 - saturate(-(dEnv + safeInset) / fEnv);
        float g2Env = gEnv * gEnv;
        return 1.0 - (4.0 * g2Env * gEnv - 3.0 * g2Env * g2Env);
    }
    if (_OutwardFeatherMode > 0.5)
    {
        float invHeight = 0.084 / max(_FeatherWidth, 0.001);
        float rOut = min(0.022 / invHeight, min(halfMaskWidth, 0.5) * 0.45);
        float2 qOut = abs(float2(nx, ny)) - float2(halfMaskWidth - rOut, 0.5 - rOut);
        float dOut = length(max(qOut, 0.0)) + min(max(qOut.x, qOut.y), 0.0) - rOut;
        if (dOut >= 0.0) return 0.0;
        float wOut = max(0.022 / invHeight, 0.0005);
        if (dOut <= -wOut) return 1.0;
        float gOut = 1.0 - saturate(-dOut / wOut);
        float sOut = 1.0 - (4.0 * gOut * gOut * gOut - 3.0 * gOut * gOut * gOut * gOut);
        float fEdge = lerp(0.76, 0.82, saturate(_Immersive));
        float f0 = lerp(0.32, 0.42, saturate(_Immersive));
        float tot = lerp(1.0 - (1.0 - fEdge) * gOut * gOut, 1.0 - (1.0 - f0) * gOut * gOut, saturate(_RelightBlend));
        float ptA = (1.0 - sOut) * tot;
        return saturate(sOut * tot / max(1.0 - ptA, 0.001));
    }
    float r = _CornerRNorm;
    float dx = abs(nx) - (halfMaskWidth - r);
    float dy = abs(ny) - (0.5 - r);
    float externalDist = length(max(float2(dx, dy), 0.0)) - r;
    float diff = dx - dy;
    float internalCorner = -0.5 * (sqrt(max(2.0 * r * r - diff * diff, 0.0)) - dx - dy);
    float internalDist = abs(diff) < r ? internalCorner : -min(abs(dx - r), abs(dy - r));
    float dist = externalDist > 0.0 ? externalDist : internalDist;

    float immersive = saturate(_Immersive);
    float slider = saturate(_SliderValue);
    float relight = saturate(_RelightBlend);
    float invHeight = 0.084 / max(_FeatherWidth, 0.001);
    float k = lerp(16.0, 1.5 + 3.5 * (1.0 - slider), immersive) * invHeight;
    float q = lerp(0.4, 0.3, immersive);
    float innerRatio = (1.0 - 0.6 * (1.0 - slider)) * immersive;
    float feather = lerp(_FeatherWidth, _FeatherWidth * (0.2 / 0.084), immersive) * lerp(1.0, 0.64, relight);
    float glow = 1.0 - saturate(-dist / max(feather, 0.00001));
    float screen = 1.0 - (4.0 * glow * glow * glow - 3.0 * glow * glow * glow * glow);
    float separator = -2.0 * q / (k * (1.0 - q));
    float distanceToEdge = dist + separator * innerRatio;
    float outer = (1.0 - q) / (1.0 + k * distanceToEdge);
    float numerator = k * distanceToEdge * (1.0 - q) + 2.0 * q;
    float inner = distanceToEdge < separator ? 1.0 : 1.0 - numerator * numerator / (4.0 * q);
    float totalOrig = saturate(distanceToEdge > 0.0 ? outer : inner);
    float f0 = lerp(0.26, 0.34, immersive);
    float kRel = lerp(18.0, 6.0 + 6.0 * (1.0 - slider), immersive) * invHeight;
    float totalRel = dist > 0.0 ? f0 / (1.0 + kRel * dist) : (1.0 - (1.0 - f0) * glow * glow);
    float total = lerp(totalOrig, totalRel, relight);
    float passthroughAlpha = (1.0 - screen) * total;
    return saturate(screen * total / max(1.0 - passthroughAlpha, 0.001));
}
#endif
