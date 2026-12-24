Shader "Hidden/ABPlayer/MusicWorlds/WhaleSongSea"
{
    SubShader
    {
        Tags { "Queue"="Geometry-20" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "WhaleSong.cginc"
            struct Input { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output { float4 pos : SV_POSITION; float3 local : TEXCOORD0; float3 eye : TEXCOORD1; UNITY_VERTEX_OUTPUT_STEREO };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.local = v.vertex.xyz;
                o.eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float3 d = normalize(i.local - i.eye);
                half3 c = seaColour(d);
                if (d.y > .02)
                {
                    float range = (SURFACE - i.eye.y) / d.y;
                    float2 hit = i.eye.xz + d.xz * range;
                    float ripple = seaRipple(hit * .42 + 30, MW_TIME * .55);
                    float broad = seaRipple(hit * .13 + 11, MW_TIME * .3);
                    // Beats land on the surface as rings.
                    float4 miss = (length(hit) - _MW_ShellAge * 12) / 1.4;
                    float ring = dot(exp(-miss * miss) * _MW_ShellPower * exp(-_MW_ShellAge * .85), 1);
                    // Only a cone straight up opens onto the sky. Outside it the surface mirrors the deep.
                    float edge = d.y + (ripple - .4) * .09 + ring * .11;
                    float window = smoothstep(.6, .8, edge);
                    float thin = seaClear(range * .62);
                    float2 moon = hit - float2(1.5, 7);
                    float disc = exp(-dot(moon, moon) * .02);
                    float light = window * (.08 + .7 * ripple + .45 * broad + disc * (1.1 + ripple)) + (1 - window) * (ripple * .13 + broad * .06);
                    half3 surfCol = lerp(_Moon, _Glow, saturate(.22 * MW_CHORD_CHANGE + .18 * MW_CHORUS));
                    c += surfCol * (light * (.54 + .44 * MW_MID + .22 * MW_KICK + .8 * MW_CHORUS) + ring * (.65 + 1.2 * ripple)) * thin * (1 - .52 * MW_BUILD);
                }
                c = mwDither(mwTone(c), i.pos.xy) * MW_FADE;
                return half4(c, _MW_Line.w > .5 ? .35 * MW_FADE : MW_FADE);
            }
            ENDCG
        }
    }
}
