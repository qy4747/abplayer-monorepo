Shader "ABPlayer/ComicStereo"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "black" {}
        _DepthTex ("Refined Inverse Depth", 2D) = "gray" {}
        _DestRect ("Destination Normalized Rect (x,y,w,h)", Vector) = (0, 0, 1, 1)
        _FillColor ("Fill Color", Color) = (0, 0, 0, 0.24)
        _OnDevice3D ("On-Device 3D Enabled", Float) = 1
        _DepthStrength ("Stereo Disparity Strength", Range(0, 0.05)) = 0.018
        _DepthConvergence ("Zero-Parallax Convergence", Range(0.1, 0.9)) = 0.50
        _DepthContrast ("Depth Contrast", Range(0.5, 1.6)) = 1.0
        _DepthMix ("Depth Blend Mix", Range(0, 1)) = 1.0
        _StereoEyeOverride ("Stereo Eye Override (0=L, 1=R)", Float) = 0
        _StereoConvergenceShift ("SBS Convergence Shift", Range(-0.04, 0.04)) = 0
        _StereoSharpness ("Perceptual Luma Sharpening", Range(0, 1)) = 0
        _UpscaleSize ("Source & Dest Size (srcW,srcH,dstW,dstH)", Vector) = (1, 1, 1, 1)
        _UpscaleMode ("Upscale Mode (0=CatmullRom, 1=ExactPad)", Float) = 0
    }

    SubShader
    {
        // Pass 0: One-shot bake of a mono comic page + V14 depth map into one eye sub-rect of the Full-SBS RT.
        Pass
        {
            Name "BakeOnDeviceEye"
            Cull Off ZWrite Off ZTest Always
            Blend Off

            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vertBake
            #pragma fragment fragBakeOnDevice
            #include "UnityCG.cginc"
            #include "../../Shaders/ABPlayerOnDevice3D.cginc"

            sampler2D _MainTex;
            float4 _DestRect;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
            };

            v2f vertBake(appdata_img v)
            {
                v2f o;
                float4 rectPos = float4(_DestRect.xy + v.vertex.xy * _DestRect.zw, v.vertex.z, 1.0);
                o.pos = UnityObjectToClipPos(rectPos);
                o.uv = v.texcoord.xy;
                return o;
            }

            fixed4 fragBakeOnDevice(v2f i) : SV_Target
            {
                float eye = step(0.5, _StereoEyeOverride);
                float2 sampleUV = _OnDevice3D > 0.5 ? ABPlayerOnDevice3DWarpUV(i.uv, eye) : i.uv;
                fixed4 c = tex2Dgrad(_MainTex, sampleUV, ddx(i.uv), ddy(i.uv));
                return fixed4(c.rgb, 1.0);
            }
            ENDCG
        }

        // Pass 1: One-shot bake of one eye half from a PC spatial-3d-server Full-SBS texture into the Full-SBS RT.
        Pass
        {
            Name "BakePcSbsEye"
            Cull Off ZWrite Off ZTest Always
            Blend Off

            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vertBake
            #pragma fragment fragBakePcSbs
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float4 _DestRect;
            float _StereoEyeOverride;
            float _StereoConvergenceShift;
            float _StereoSharpness;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
            };

            v2f vertBake(appdata_img v)
            {
                v2f o;
                float4 rectPos = float4(_DestRect.xy + v.vertex.xy * _DestRect.zw, v.vertex.z, 1.0);
                o.pos = UnityObjectToClipPos(rectPos);
                o.uv = v.texcoord.xy;
                return o;
            }

            fixed4 fragBakePcSbs(v2f i) : SV_Target
            {
                float eye = step(0.5, _StereoEyeOverride);
                float2 stereoUV = i.uv;
                if (abs(_StereoConvergenceShift) > 0.0001)
                    stereoUV.x = (stereoUV.x - 0.5) * (1.0 - abs(_StereoConvergenceShift)) + 0.5 + (0.5 - eye) * _StereoConvergenceShift;
                float halfTexelX = _MainTex_TexelSize.x * 0.5;
                float halfTexelY = _MainTex_TexelSize.y * 0.5;
                float eyeMinU = eye * 0.5 + halfTexelX;
                float eyeMaxU = (eye + 1.0) * 0.5 - halfTexelX;
                float2 sbsUV = float2(
                    clamp(stereoUV.x * 0.5 + eye * 0.5, eyeMinU, eyeMaxU),
                    clamp(stereoUV.y, halfTexelY, 1.0 - halfTexelY));
                fixed4 c = tex2D(_MainTex, sbsUV);
                if (_StereoSharpness > 0.001)
                {
                    float3 nL = tex2D(_MainTex, float2(max(eyeMinU, sbsUV.x - _MainTex_TexelSize.x), sbsUV.y)).rgb;
                    float3 nR = tex2D(_MainTex, float2(min(eyeMaxU, sbsUV.x + _MainTex_TexelSize.x), sbsUV.y)).rgb;
                    float3 nD = tex2D(_MainTex, float2(sbsUV.x, max(halfTexelY, sbsUV.y - _MainTex_TexelSize.y))).rgb;
                    float3 nU = tex2D(_MainTex, float2(sbsUV.x, min(1.0 - halfTexelY, sbsUV.y + _MainTex_TexelSize.y))).rgb;
                    // Perceptual gamma-space luma sharpening: crisp black-on-white strokes without color shift or seam bleed.
                    float3 gC = sqrt(max(c.rgb, 0.0));
                    float3 gAvg = 0.25 * (sqrt(max(nL, 0.0)) + sqrt(max(nR, 0.0)) + sqrt(max(nD, 0.0)) + sqrt(max(nU, 0.0)));
                    float delta = dot(gC - gAvg, float3(0.299, 0.587, 0.114));
                    float adj = clamp(delta * _StereoSharpness, -0.22, 0.22);
                    float3 gOut = saturate(gC + adj);
                    c.rgb = gOut * gOut;
                }
                return fixed4(c.rgb, 1.0);
            }
            ENDCG
        }

        // Pass 2: Subtle center spine shadow inside the Full-SBS RT for two-page spreads.
        Pass
        {
            Name "BakeSolidColor"
            Cull Off ZWrite Off ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha

            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vertBake
            #pragma fragment fragSolid
            #include "UnityCG.cginc"

            float4 _DestRect;
            fixed4 _FillColor;

            struct v2f
            {
                float4 pos : SV_POSITION;
            };

            v2f vertBake(appdata_img v)
            {
                v2f o;
                float4 rectPos = float4(_DestRect.xy + v.vertex.xy * _DestRect.zw, v.vertex.z, 1.0);
                o.pos = UnityObjectToClipPos(rectPos);
                return o;
            }

            fixed4 fragSolid(v2f i) : SV_Target
            {
                return _FillColor;
            }
            ENDCG
        }

        // Pass 3: Crisp 9-tap Catmull-Rom bicubic upscale (or exact 1:1 edge-pad for odd dimensions)
        // before feeding low-res comic pages into B3110 Mono2Stereo.
        Pass
        {
            Name "UpscaleCatmullRom"
            Cull Off ZWrite Off ZTest Always
            Blend Off

            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment fragUpscale
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _UpscaleSize;
            float _UpscaleMode;

            fixed4 fragUpscale(v2f_img i) : SV_Target
            {
                float2 srcSize = max(_UpscaleSize.xy, float2(1.0, 1.0));
                float2 dstSize = max(_UpscaleSize.zw, float2(1.0, 1.0));
                if (_UpscaleMode > 0.5)
                {
                    float2 dstPx = floor(i.uv * dstSize);
                    float2 srcUv = (min(dstPx, srcSize - 1.0) + 0.5) / srcSize;
                    return fixed4(tex2D(_MainTex, srcUv).rgb, 1.0);
                }

                float2 samplePos = i.uv * srcSize;
                float2 texPos1 = floor(samplePos - 0.5) + 0.5;
                float2 f = samplePos - texPos1;
                float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
                float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
                float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
                float2 w3 = f * f * (-0.5 + 0.5 * f);
                float2 w12 = w1 + w2;
                float2 offset12 = w2 / max(w12, 1e-5);

                float2 invSize = 1.0 / srcSize;
                float2 minUv = 0.5 * invSize;
                float2 maxUv = 1.0 - minUv;
                float2 texPos0 = clamp((texPos1 - 1.0) * invSize, minUv, maxUv);
                float2 texPos3 = clamp((texPos1 + 2.0) * invSize, minUv, maxUv);
                float2 texPos12 = clamp((texPos1 + offset12) * invSize, minUv, maxUv);

                float3 result = 0.0;
                result += tex2D(_MainTex, float2(texPos0.x,  texPos0.y)).rgb  * (w0.x  * w0.y);
                result += tex2D(_MainTex, float2(texPos12.x, texPos0.y)).rgb  * (w12.x * w0.y);
                result += tex2D(_MainTex, float2(texPos3.x,  texPos0.y)).rgb  * (w3.x  * w0.y);

                result += tex2D(_MainTex, float2(texPos0.x,  texPos12.y)).rgb * (w0.x  * w12.y);
                result += tex2D(_MainTex, float2(texPos12.x, texPos12.y)).rgb * (w12.x * w12.y);
                result += tex2D(_MainTex, float2(texPos3.x,  texPos12.y)).rgb * (w3.x  * w12.y);

                result += tex2D(_MainTex, float2(texPos0.x,  texPos3.y)).rgb  * (w0.x  * w3.y);
                result += tex2D(_MainTex, float2(texPos12.x, texPos3.y)).rgb  * (w12.x * w3.y);
                result += tex2D(_MainTex, float2(texPos3.x,  texPos3.y)).rgb  * (w3.x  * w3.y);
                return fixed4(saturate(result), 1.0);
            }
            ENDCG
        }
    }
}
