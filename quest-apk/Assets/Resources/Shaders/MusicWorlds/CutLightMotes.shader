Shader "Hidden/ABPlayer/MusicWorlds/CutLightMotes"
{
    SubShader
    {
        Tags { "Queue"="Transparent+4" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One One, One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_instancing
            #include "CutLight.cginc"
            struct Input
            {
                float4 vertex : POSITION;
                float2 corner : TEXCOORD0;
                float4 data : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float2 corner : TEXCOORD0;
                half3 tint : COLOR;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float t = MW_TIME;
                float3 p = v.vertex.xyz;
                p += float3(.006, -.0045, .008) * t * lerp(.3, 1.6, v.data.x);
                p = frac(p);
                p = float3((p.x - .5) * 13, -1.5 + p.y * 7, -4 + p.z * 16);
                p += .22 * float3(sin(t * .3 + v.data.y * 40), sin(t * .23 + v.data.z * 40), cos(t * .27 + v.data.w * 40));
                // Air pushed away by a passing palm.
                for (int k = 0; k < 2; k++)
                {
                    float4 hand = k ? _MW_HandR : _MW_HandL;
                    float3 away = p - hand.xyz;
                    float d = length(away);
                    p += away / max(.05, d) * .28 * exp(-d * d * 9) * hand.w;
                }
                float a = cutMask(cutThrough(_LampA.xyz, p), 1.5), b = cutMask(cutThrough(_LampB.xyz, p), 1.5);
                float3 eye = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz;
                float range = length(p - eye);
                float3 look = (p - eye) / range, right = normalize(cross(float3(0, 1, 0), look)), up = cross(look, right);
                float size = lerp(.0016, .0062, pow(v.data.z, 4)) * (1 + range * .12);
                p += (right * v.corner.x + up * v.corner.y) * size;
                o.pos = UnityObjectToClipPos(float4(p, 1));
                o.corner = v.corner;
                float near = smoothstep(.2, .7, range);
                float glint = .5 + .5 * sin(t * lerp(.8, 3, v.data.w) + v.data.x * 80);
                o.tint = (lampColourA() * a + lampColourB() * b) * near * (.16 + .85 * glint * glint) *
                    (.32 + .48 * MW_BASS + .36 * MW_HIGH + .22 * MW_KICK + .35 * MW_HIHAT) * (.78 + .48 * MW_CHORUS) * MW_FADE;
                return o;
            }
            half4 frag(Output i) : SV_Target
            {
                float fall = saturate(1 - dot(i.corner, i.corner));
                return mwAdditive(i.tint * fall * fall);
            }
            ENDCG
        }
    }
}
