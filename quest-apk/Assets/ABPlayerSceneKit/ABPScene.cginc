#ifndef ABP_SCENE_KIT_INCLUDED
#define ABP_SCENE_KIT_INCLUDED
// Include UnityCG.cginc before this file.
// Do not redeclare these as material properties. They are global host inputs.
float4 _ABPSceneMedia;      // video, photo, brightness, arrival
float4 _ABPScenePlayback;   // playing, seconds, duration (0 for unknown), immersion
float4 _ABPSceneScreen;     // screen centre (world metres), half width
float4 _ABPSceneTint;       // ambient RGB, luma (zero when unlinked)
float4 _ABPSceneChat;       // visible count, reaction number, age (s), alpha
sampler2D _ABPSceneMirror;  // optional film reflection, black if unavailable
float4 _ABPSceneMirrorInfo; // width, average LOD, reserved, available
float4 _ABPSceneRight;      // world-space screen half-axis, right
float4 _ABPSceneUp;         // world-space screen half-axis, up
float _ABPlayerGlassCapture;// 1 during 360 frosted-glass background capture, 0 normally

float ABPSceneBeat(float duration)
{
    return _ABPSceneChat.w * saturate(1.0 - _ABPSceneChat.z / max(duration, 0.001));
}

#ifndef ABP_ENVIRONMENT_FILM_LIGHT
#define ABP_ENVIRONMENT_FILM_LIGHT
#ifndef UNITY_PI
#define UNITY_PI 3.141592659h
#endif
#ifndef UNITY_BRANCH
#define UNITY_BRANCH
#endif

// Shared rectangular screen area-light and house dimmer published for all virtual scenes.
// A zero _ABPFilmOrigin.w means the film emitter is inactive (unlinked, idle, or preview).
sampler2D _ABPFilmRadiance; // 8x4 mipmapped linear screen radiance (single-eye cropped)
float4 _ABPFilmOrigin;      // centre (world metres), inverse half height
float4 _ABPFilmRight;       // unit right, aspect (w / h)
float4 _ABPFilmUp;          // unit up, inverse aspect (h / w)
float4 _ABPFilmFront;       // unit vector towards audience, emitted intensity
half _ABPFilmImmersion;     // immersive relight blend (0..1)
half _ABPHouseDimming;      // house light dimming (0..1)

half ABPHouseLight(half residual) { return lerp(1.0h, residual, _ABPHouseDimming); }

bool ABPFilmActive() { return _ABPFilmOrigin.w > 0; }

float3 ABPFilmCoords(float3 world)
{
    float3 p = (world - _ABPFilmOrigin.xyz) * _ABPFilmOrigin.w;
    return float3(dot(p, _ABPFilmRight.xyz), dot(p, _ABPFilmUp.xyz), dot(p, _ABPFilmFront.xyz));
}

half3 ABPFilmSample(float2 relative, float lod)
{
    float2 uv = saturate(.5 + .5 * relative * float2(_ABPFilmUp.w, 1));
    return tex2Dlod(_ABPFilmRadiance, float4(uv, 0, lod)).rgb * _ABPFilmFront.w;
}

half3 ABPFilmDiffuse(float3 world, float3 normal)
{
    float3 p = ABPFilmCoords(world);
    float2 halfSize = float2(_ABPFilmRight.w, 1);
    float2 nearest = clamp(p.xy, -halfSize, halfSize);
    float2 outside = p.xy - nearest;
    float d2 = dot(outside, outside) + p.z * p.z;
    float area = 4 * halfSize.x;
    float spread = d2 / (d2 + area);
    float2 projected = nearest * (.87 - .64 * spread);
    float3 toLight = (projected.x - p.x) * _ABPFilmRight.xyz +
                     (projected.y - p.y) * _ABPFilmUp.xyz - p.z * _ABPFilmFront.xyz;
    float inverse = rsqrt(dot(toLight, toLight) + .065);
    float cosine = saturate(dot(normal, toLight) * inverse);
    float emission = saturate(abs(p.z) * inverse);
    float front = smoothstep(-.16, .36, p.z);
    float solid = area / (area + UNITY_PI * (d2 + .2 * dot(outside, outside)));
    float bounce = lerp(.045, .19, 1 - front) * solid;
    float direct = front * (.16 + .84 * emission) * (.055 + .945 * cosine);
    float2 bias = float2(dot(normal, _ABPFilmRight.xyz), dot(normal, _ABPFilmUp.xyz));
    half3 c = ABPFilmSample(projected + .29 * bias, .75 + 2.25 * spread);
    float indirect = _ABPFilmImmersion * .041 / (1 + .09 * d2);
    return c * (solid * (direct + bounce) + indirect);
}

half3 ABPFilmSheen(float3 world, float3 normal, float roughness, float3 eye)
{
    float3 p = ABPFilmCoords(world);
    float3 v = world - eye;
    float3 ray = reflect(v * rsqrt(max(dot(v, v), 1e-5)), normal);
    float towards = -dot(ray, _ABPFilmFront.xyz);
    half3 sheen = 0;
    UNITY_BRANCH if (towards > 0 && p.z > 0)
    {
        float travel = p.z / max(.04, towards);
        float2 q = p.xy + travel * float2(dot(ray, _ABPFilmRight.xyz), dot(ray, _ABPFilmUp.xyz));
        float blur = .18 + roughness * max(travel, 0);
        float2 edge = max(abs(q) - float2(_ABPFilmRight.w, 1), 0);
        float cover = 1 - smoothstep(0, blur * blur, dot(edge, edge));
        UNITY_BRANCH if (cover > 0)
        {
            float weight = saturate(towards * 6) * smoothstep(0, .15, p.z) * cover / (1 + blur * blur);
            sheen = ABPFilmSample(q, min(3, 1.25 + blur)) * weight;
        }
    }
    return sheen;
}

half3 ABPFilmSheen(float3 world, float3 normal, float roughness)
{
    return ABPFilmSheen(world, normal, roughness, _WorldSpaceCameraPos);
}

half3 ABPVenueLight(float3 world, half3 normal, half gloss, half3 fallback, float3 eye)
{
    half3 light = fallback;
    UNITY_BRANCH if (ABPFilmActive())
    {
        float3 n = normal * rsqrt(max(dot(normal, normal), .0001));
        light = ABPFilmDiffuse(world, n) * 2.35h;
        UNITY_BRANCH if (gloss > .01h)
            light += ABPFilmSheen(world, n, .33 - .20 * saturate(gloss), eye) * (1.32h * saturate(gloss));
    }
    return light;
}

half3 ABPVenueLight(float3 world, half3 normal, half gloss, half3 fallback)
{
    return ABPVenueLight(world, normal, gloss, fallback, _WorldSpaceCameraPos);
}

half3 ABPFilmSpill(float3 world)
{
    float3 p = ABPFilmCoords(world);
    float2 edge = max(abs(p.xy) - float2(_ABPFilmRight.w, 1), 0);
    float d2 = dot(edge, edge) + p.z * p.z;
    float reach = 1 / (1 + .36 * d2 / max(.1, _ABPFilmRight.w));
    return ABPFilmSample(p.xy * reach, 3 - 2 * reach) * reach;
}
#endif

// Opt-in per-renderer MaterialPropertyBlock inputs injected on fixed-screen venues
// when the viewer unlocks the floating free screen (#define ABP_USE_SCREEN_HOUSING before including).
#ifdef ABP_USE_SCREEN_HOUSING
half _HideScreenHousing;
float4 _ScreenHousingMin;
float4 _ScreenHousingMax;

bool ABPShouldHideScreenHousing(float3 localPos)
{
    return _HideScreenHousing > 0.5h &&
           all(localPos >= _ScreenHousingMin.xyz) &&
           all(localPos <= _ScreenHousingMax.xyz);
}
#endif
#endif
