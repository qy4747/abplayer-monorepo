Shader "Hidden/ABPlayer/MusicStageVinyl"
{
    Properties
    {
        _CoverTex ("Album Cover", 2D) = "black" {}
        _ColorA ("Accent Color", Color) = (0.45, 0.72, 1.0, 1.0)
        _ColorB ("Rim Color", Color) = (0.85, 0.42, 0.95, 1.0)
        _Params ("HasCover SpinAngle Beat Alpha", Vector) = (0, 0, 0, 1)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+8" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Pass
        {
            Cull Off
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma target 3.5
            #pragma multi_compile_instancing
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _CoverTex;
            half4 _ColorA, _ColorB;
            float4 _Params; // x=hasCover, y=spinAngleRad, z=beat, w=alpha

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float2 p = i.uv * 2.0 - 1.0;
                float r = length(p);
                float outerMask = smoothstep(1.0, 0.975, r);
                if (outerMask <= 0.001) discard;

                float hasCover = _Params.x;
                float spin = _Params.y;
                float beat = _Params.z;
                float alpha = saturate(_Params.w);

                // Rotate cover & grooves in-shader (keeps quad specular light fixed in world space!)
                float cs = cos(spin);
                float sn = sin(spin);
                float2 rp = float2(p.x * cs - p.y * sn, p.x * sn + p.y * cs);

                // Dark brushed vinyl base with concentric micro-grooves
                float groove = 0.5 + 0.5 * sin(r * 210.0 + sin(r * 28.0) * 1.5);
                half3 vinylCol = half3(0.045, 0.048, 0.058) + groove * half3(0.022, 0.024, 0.032);

                // Anisotropic vinyl sheen (2 opposite studio light streaks fixed in space)
                float ang = atan2(p.y, p.x);
                float aniso = pow(abs(cos(ang * 2.0 - 0.85)), 7.0);
                float trackBand = smoothstep(0.56, 0.64, r) * smoothstep(0.97, 0.90, r);
                vinylCol += lerp(_ColorA.rgb, half3(1.0, 1.0, 1.0), 0.55) * aniso * trackBand * (0.28 + 0.22 * beat);

                // Luminous outer holographic bevel rim
                float rim = smoothstep(0.92, 0.985, r);
                vinylCol += lerp(_ColorA.rgb, _ColorB.rgb, 0.5 + 0.5 * sin(ang * 2.0 + spin)) * rim * (0.55 + 0.55 * beat);

                // Inner glowing accent ring separating vinyl and album art label
                float innerRing = exp(-abs(r - 0.585) * 48.0);
                vinylCol += _ColorA.rgb * innerRing * (0.65 + 0.55 * beat);

                // Center album artwork (r < 0.58)
                float artMask = smoothstep(0.585, 0.565, r);
                if (artMask > 0.001)
                {
                    float2 artUv = rp / 1.16 + 0.5;
                    half3 artCol = hasCover > 0.5
                        ? tex2D(_CoverTex, artUv).rgb
                        : lerp(_ColorA.rgb * 0.45, _ColorB.rgb * 0.55, saturate(artUv.y));
                    // Subtle glass specular sweep over cover art
                    float glass = smoothstep(0.35, 0.95, dot(normalize(p + 1e-4), normalize(float2(-0.6, 0.8)))) * 0.09;
                    artCol += glass;
                    vinylCol = lerp(vinylCol, artCol, artMask);
                }

                // Metallic spindle hole in center (r < 0.075)
                float spindleRim = exp(-abs(r - 0.082) * 75.0);
                vinylCol += half3(0.75, 0.78, 0.85) * spindleRim * 0.6;
                float holeMask = smoothstep(0.068, 0.052, r);
                float finalAlpha = outerMask * (1.0 - holeMask * 0.92) * alpha;

                return half4(vinylCol, saturate(finalAlpha));
            }
            ENDCG
        }
    }
}
