Shader "Hidden/ABPlayer/MusicWorlds/LightForestAir"
{
    SubShader
    {
        Tags { "Queue"="Transparent-2" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "MusicWorld.cginc"
            struct Input { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output { float4 pos : SV_POSITION; float3 dir : TEXCOORD0; UNITY_VERTEX_OUTPUT_STEREO };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.dir = v.vertex.xyz;
                return o;
            }
            // Light scattered by all the lamps too far away to see singly.
            half4 frag(Output i) : SV_Target
            {
                if (_MW_Line.w > .5 && _ABP_StraightAlpha > .5) return 0;
                float3 d = normalize(i.dir);
                float turn = atan2(d.x, d.z), t = MW_TIME;
                float kick = mwHeard(.05, 1.4), body = mwHeard(.34, 1.4);
                float low = exp(-pow((d.y + .14 - .05 * sin(turn * 3 + t * .3)) / .13, 2)) * (.35 + body + .8 * kick);
                float lobes = .5 + .3 * sin(turn * 2 - t * .35) + .2 * sin(turn * 5 + t * .5 + d.y * 4);
                float landing = exp(-MW_DROP * .8) * MW_CHORUS;
                float climax = smoothstep(.3, .9, MW_CHORUS);
                half3 c = mwPalette(.35 + .25 * sin(turn + t * .2)) * low * .08 * (.3 + .7 * climax);
                c += mwPalette(lobes) * (.03 + .075 * mwHeard(abs(d.y) * .8, 1.2)) * exp(-abs(d.y) * 1.3) * climax;
                c += mwPalette(.9) * landing * .045;
                c *= (1 - .85 * MW_BUILD) * MW_FADE;
                return half4(mwDither(mwTone(c), i.pos.xy), 0);
            }
            ENDCG
        }
    }
}