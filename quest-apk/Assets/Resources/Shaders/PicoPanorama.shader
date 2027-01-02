Shader "Hidden/ABPlayer/PicoPanorama"
{
    Properties
    {
        _MainTex ("Source-packed panorama", 2D) = "black" {}
        _VideoSaturation ("Video saturation", Range(0, 2)) = 1
    }
    SubShader
    {
        // Render behind the subtitle and controls' transparent hole punches.
        Tags { "Queue"="Transparent-100" "RenderType"="Transparent" "DisableBatching"="True" }
        Cull Off ZWrite Off ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile_local _ ABPLAYER_PANO_CHROMA
            #pragma multi_compile_local _ ABPLAYER_ENABLE_DV5
            #pragma multi_compile_local _ ABPLAYER_PANO_RVM
            #include "../../Shaders/ABPlayerVideoSampling.cginc"

            sampler2D _MainTex;
            float4 _ProjectionParamsPano; // 360, stereo layout, sphere displacement, disparity
            float4 _PanoExtra; // verticalOffset, eyeSwap, 0, 0
            float4 _VideoToneGain, _VideoToneOffset;
            float _VideoSaturation;
            float _Fade;
#ifdef ABPLAYER_PANO_CHROMA
            float _ChromaKeyMode;
            float4 _ChromaKeyParams; // tolerance, smoothness, spillSuppression, 0
#endif
#ifdef ABPLAYER_ENABLE_DV5
            // 0 = 8-bit SDR BT.709 sRGB tone-mapped, 1 = 10-bit HDR BT.2020 PQ direct output.
            float _Dv5OutputHdr;
            // 0 = direct (I, Ct+0.5, Cp+0.5), 1 = undo BT.2020 NCL OES YCbCr, 2 = undo BT.709 OES YCbCr.
            float _Dv5InputMode;

            float3 ABPlayerDv5PqEotf(float3 v)
            {
                float3 c = saturate(v);
                float3 p = pow(c, 32.0 / 2523.0);
                float3 n = max(p - 0.8359375, 0.0) / max(18.8515625 - 18.6875 * p, 1e-6);
                return pow(n, 16384.0 / 2610.0);
            }

            float3 ABPlayerDv5PqOetf(float3 linear01)
            {
                float3 l = saturate(linear01);
                float3 lm = pow(l, 2610.0 / 16384.0);
                float3 num = 0.8359375 + 18.8515625 * lm;
                float3 den = 1.0 + 18.6875 * lm;
                return saturate(pow(num / den, 2523.0 / 32.0));
            }

            float3 ABPlayerDv5IctcpToOutput(float3 sampleRgb)
            {
                float iVal;
                float ctVal;
                float cpVal;
                if (_Dv5InputMode < 0.5)
                {
                    iVal = sampleRgb.r;
                    ctVal = sampleRgb.g - 0.5;
                    cpVal = sampleRgb.b - 0.5;
                }
                else if (_Dv5InputMode > 1.5)
                {
                    iVal = dot(sampleRgb, float3(0.2126, 0.7152, 0.0722));
                    ctVal = (sampleRgb.b - iVal) * (1.0 / 1.8556);
                    cpVal = (sampleRgb.r - iVal) * (1.0 / 1.5748);
                }
                else
                {
                    iVal = dot(sampleRgb, float3(0.2627, 0.6780, 0.0593));
                    ctVal = (sampleRgb.b - iVal) * (1.0 / 1.8814);
                    cpVal = (sampleRgb.r - iVal) * (1.0 / 1.4746);
                }
                // ITU-R BT.2100-2 Table 7 inverse ICtCp -> PQ L'M'S' (HLSL float3x3 is row-major).
                float3 lmsPq = mul(float3x3(
                    1.0,  0.0086090370,  0.1110296250,
                    1.0, -0.0086090370, -0.1110296250,
                    1.0,  0.5600313357, -0.3206271750
                ), float3(iVal, ctVal, cpVal));
                float3 lmsLin = ABPlayerDv5PqEotf(lmsPq);
                // Exact inverse ITU-R BT.2100-2 Table 7 linear LMS -> linear BT.2020 RGB (row-major).
                float3 lin2020 = max(mul(float3x3(
                     3.4366066943, -2.5064521187,  0.0698454243,
                    -0.7913295556,  1.9836004518, -0.1922708962,
                    -0.0259498997, -0.0989137147,  1.1248636144
                ), lmsLin), 0.0);
                if (_Dv5OutputHdr > 0.5)
                {
                    return ABPlayerDv5PqOetf(lin2020);
                }
                float3 linear2020Ref = lin2020 * (10000.0 / 203.0);
                float3 rgb = mul(float3x3(
                     1.660491, -0.587641, -0.072850,
                    -0.124550,  1.132900, -0.008350,
                    -0.018151, -0.100579,  1.118730
                ), linear2020Ref);
                float y = dot(linear2020Ref, float3(0.2627, 0.6780, 0.0593));
                float mapped = y < 0.6 ? y : 1.0 - 0.16 / (y - 0.2);
                rgb = saturate(rgb * (mapped / max(y, 0.000001)));
                return lerp(12.92 * rgb, 1.055 * pow(rgb, 1.0 / 2.4) - 0.055, step(0.0031308, rgb));
            }
#endif
#ifdef ABPLAYER_PANO_RVM
            float4 _RvmParams; // threshold, edgeSoftness, foregroundBoost, mix
#endif
            struct Varyings
            {
                float4 position : SV_POSITION;
                float3 ray : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Varyings vert(ABPlayerVideoVertex v)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Varyings, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                // Center separately for each eye so that IPD comes only from the encoded views.
                float3 worldRay = mul((float3x3)unity_ObjectToWorld, v.vertex.xyz);
                o.position = UnityWorldToClipPos(_WorldSpaceCameraPos + worldRay);
                o.ray = v.vertex.xyz;
                return o;
            }
            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float eye = unity_StereoEyeIndex;
                bool full = _ProjectionParamsPano.x > 0.5;
                float layout = _ProjectionParamsPano.y;
                float3 ray = normalize(i.ray);
                // Same translated unit-sphere intersection and VR180 edge fade as FlatVideo.frag.
                float d = _ProjectionParamsPano.z;
                float dv = d * ray.z;
                float t = dv + sqrt(max(0.0, dv * dv + 1.0 - d * d));
                float3 q = normalize(t * ray - float3(0, 0, d));
                float alpha = _Fade;
                if (!full)
                {
                    clip(min(ray.z, q.z));
                    float2 rim = asin(saturate(float2(ray.z, q.z)));
                    alpha *= min(smoothstep(0.0, 0.30, rim.x), smoothstep(0.0, 0.10, rim.y));
                }
                float theta = abs(q.x) + abs(q.z) > 1e-6 ? atan2(q.x, q.z) : 0.0;
                float2 uv = float2(0.5 + theta / (full ? 2.0 * UNITY_PI : UNITY_PI),
                                   0.5 + asin(clamp(q.y, -1.0, 1.0)) / UNITY_PI);
                if (layout > 0.5)
                {
                    uv.x += (0.5 - eye) * _ProjectionParamsPano.w;
                    uv.y -= (0.5 - eye) * _PanoExtra.x;
                }
                if (full) uv.x = frac(uv.x);
                float srcEye = (layout > 0.5 && _PanoExtra.y > 0.5) ? (1.0 - eye) : eye;
                uv = ABPlayerVideoEyeUV(saturate(uv), srcEye, layout);
                half4 sampled = tex2D(_MainTex, uv);
                half3 rgb = sampled.rgb;
#ifdef ABPLAYER_ENABLE_DV5
                rgb = (half3)ABPlayerDv5IctcpToOutput((float3)rgb);
#endif
#ifdef ABPLAYER_PANO_CHROMA
                half3 preSatRgb = rgb;
#endif
                if (abs(_VideoSaturation - 1.0) > 0.001)
                {
                    half y = dot(rgb, half3(0.2126, 0.7152, 0.0722));
                    rgb = saturate(lerp(y.xxx, rgb, (half)_VideoSaturation));
                }
#ifdef ABPLAYER_PANO_CHROMA
                if (_ChromaKeyMode > 2.5)
                {
                    alpha *= saturate(sampled.a);
                }
                else if (_ChromaKeyMode > 0.5)
                {
                    float yk = dot((float3)preSatRgb, float3(0.2126, 0.7152, 0.0722));
                    float2 cbcr = float2((preSatRgb.b - yk) * 0.53890925, (preSatRgb.r - yk) * 0.63500127);
                    bool isBlue = _ChromaKeyMode > 1.5;
                    float2 target = isBlue ? float2(0.5000000, -0.0458471) : float2(-0.3854279, -0.4541529);
                    float dist = length(cbcr - target);
                    float tol = clamp(_ChromaKeyParams.x, 0.05, 0.60);
                    float sm = clamp(_ChromaKeyParams.y, 0.01, 0.30);
                    float spill = clamp(_ChromaKeyParams.z, 0.0, 1.0);
                    float keyAlpha = smoothstep(tol, tol + sm, dist);
                    float spillMask = 1.0 - smoothstep(tol, tol + sm + 0.06, dist);
                    float spillAmt = spill * spillMask;
                    if (isBlue)
                    {
                        half excess = max(rgb.b - max(rgb.r, rgb.g), 0.0h);
                        rgb.b = saturate(rgb.b - excess * (half)spillAmt);
                    }
                    else
                    {
                        half excess = max(rgb.g - max(rgb.r, rgb.b), 0.0h);
                        rgb.g = saturate(rgb.g - excess * (half)spillAmt);
                    }
                    alpha *= keyAlpha;
                }
#endif
#ifdef ABPLAYER_PANO_RVM
                float rvmMix = saturate(_RvmParams.w);
                if (rvmMix > 0.0005)
                {
                    float thr = clamp(_RvmParams.x, 0.05, 0.85);
                    float soft = clamp(_RvmParams.y, 0.02, 0.45);
                    float boost = saturate(_RvmParams.z);
                    float lo = clamp(thr - soft, 0.0, 0.98);
                    float hi = clamp(thr + soft, lo + 0.01, 1.0);
                    float matte = smoothstep(lo, hi, saturate(sampled.a));
                    if (boost > 0.001)
                    {
                        float power = 1.0 - 0.55 * boost;
                        matte = matte <= 0.0 ? 0.0 : (matte >= 1.0 ? 1.0 : pow(matte, power));
                    }
                    alpha *= saturate(lerp(1.0, matte, rvmMix));
                }
#endif
                #ifndef UNITY_COLORSPACE_GAMMA
                    #ifdef ABPLAYER_ENABLE_DV5
                    if (_Dv5OutputHdr <= 0.5)
                        rgb = GammaToLinearSpace(rgb);
                    #else
                    rgb = GammaToLinearSpace(rgb);
                    #endif
                #endif
                return half4(saturate(rgb * _VideoToneGain.rgb + _VideoToneOffset.rgb), alpha);
            }
            ENDCG
        }
    }
}
