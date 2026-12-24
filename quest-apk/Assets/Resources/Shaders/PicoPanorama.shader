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
            #include "../../Shaders/ABPlayerVideoSampling.cginc"

            sampler2D _MainTex;
            float4 _ProjectionParamsPano; // 360, stereo layout, sphere displacement, disparity
            float4 _VideoToneGain, _VideoToneOffset;
            float _VideoSaturation;
            float _Fade;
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
                if (layout > 0.5) uv.x += (0.5 - eye) * _ProjectionParamsPano.w;
                if (full) uv.x = frac(uv.x);
                uv = ABPlayerVideoEyeUV(saturate(uv), eye, layout);
                half3 rgb = tex2D(_MainTex, uv).rgb;
                if (abs(_VideoSaturation - 1.0) > 0.001)
                {
                    half y = dot(rgb, half3(0.2126, 0.7152, 0.0722));
                    rgb = saturate(lerp(y.xxx, rgb, (half)_VideoSaturation));
                }
                #ifndef UNITY_COLORSPACE_GAMMA
                    rgb = GammaToLinearSpace(rgb);
                #endif
                return half4(saturate(rgb * _VideoToneGain.rgb + _VideoToneOffset.rgb), alpha);
            }
            ENDCG
        }
    }
}
