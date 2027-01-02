Shader "ABPlayer/Starsea"
{
    Properties
    {
        _MainTex("Surface", 2D) = "white" {}
        _VenueLighting("Film color and exposure", Vector) = (0,0,0,1)
        _BroadcastLive("Hide idle image", Float) = 0
        _Style("Cue type", Float) = 0
        _StarStage("Time, beat, excitement, tension", Vector) = (0,0,0,0)
        _StarSweepLeft("Left floor and stand targets", Vector) = (0,0,0,0)
        _StarSweepRight("Right floor and stand targets", Vector) = (0,0,0,0)
        _StarFinale("Burst time, active, variation, glow", Vector) = (0,0,0,0)
        _StarFlow("Flame flow", 2D) = "gray" {}
        _Add("Additive", Float) = 0
        _Write("Depth write", Float) = 1
        _HideScreenHousing("Hide fixed screen housing", Float) = 0
        _ScreenHousingMin("Screen housing min", Vector) = (0,0,0,0)
        _ScreenHousingMax("Screen housing max", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "DisableBatching"="True" }
        Pass
        {
            Cull Off
            ZWrite [_Write]
            Blend One [_Add]
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing
            #pragma shader_feature_local _ STARSEA_RIG STARSEA_BOWL
            #include "UnityCG.cginc"
            #include "../EnvironmentFilmLight.cginc"
            #include "StarseaMotion.hlsl"
            float4 _StarStage, _StarFinale;
            float4 _StarSweepLeft, _StarSweepRight;
            static const half3 StarFloorLight=half3(.36,.68,1);
            static const half3 StarTierLight=half3(1,.55,.45);
            static const float3 StarFloorLamp=float3(14.2,14.25,17.35);
            float4 StarAim(float x) { return x < 0 ? _StarSweepLeft : _StarSweepRight; }
            half StarPower()
            {
                return (.32h + .53h*_StarStage.z + .36h*_StarStage.y) *
                    (1-.54h*_StarStage.w)*(1-.49h*_StarFinale.w);
            }
            // The middle stand rises from y=6.31 to 12.97 over radii 26.9 to 36.
            float3 StarTier(float2 aim) { return float3(aim.x,9.46,aim.y); }
            #ifdef STARSEA_RIG
            #include "StarseaRig.hlsl"
            #endif
            sampler2D _MainTex;
            half4 _VenueLighting;
            half _BroadcastLive, _Style, _Add, _HideScreenHousing;
            float4 _ScreenHousingMin, _ScreenHousingMax;

            struct Input
            {
                float4 pos : POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
                float4 cue : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 rgb : TEXCOORD1;
                #ifdef STARSEA_RIG
                half shape : TEXCOORD2;
                #elif defined(STARSEA_BOWL)
                half3 pool : TEXCOORD2;
                #endif
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                UNITY_SETUP_INSTANCE_ID(v);
                Output o;
                UNITY_INITIALIZE_OUTPUT(Output, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                int style=(int)_Style;
                float seconds = _StarStage.x > 0 ? _StarStage.x : _Time.y;
                #ifdef STARSEA_RIG
                o.shape = 0;
                if (v.cue.w < 0)
                {
                    o.uv = v.uv;
                    o.rgb = GammaToLinearSpace(v.color.rgb);
                    float3 p = v.pos.xyz;
                    bool dust = v.cue.w <= -10 && v.cue.z < 0;
                    if (_HideScreenHousing > .5h || (v.cue.w < -2 && _StarFinale.y < .5 && !dust))
                    {
                        o.pos = float4(0,0,-2,1);
                        return o;
                    }
                    StarseaRig(p,o.uv,o.rgb,v.cue,seconds,o.shape);
                    o.rgb *= _VenueLighting.w * ABPHouseLight(.07h);
                    o.pos = UnityObjectToClipPos(float4(p,1));
                    return o;
                }
                #endif
                if (_HideScreenHousing > 0.5h &&
                    all(v.pos.xyz >= _ScreenHousingMin.xyz) &&
                    all(v.pos.xyz <= _ScreenHousingMax.xyz) &&
                    (style == 6 || v.pos.y < 0.95 || v.pos.y > 13.30))
                {
                    o.pos = float4(0, 0, -2, 1);
                    return o;
                }
                float3 local=v.pos.xyz;
                // Drive the rig with one smoothed signal so beams do not tear apart.
                half3 light=max(_VenueLighting.rgb,0);
                float energy=saturate(dot(light,half3(.45,.9,.34)));
                float beat=max(energy*.55,_StarStage.y);
                float gain=StarseaMotion(local,v.uv,v.cue,seconds,beat,style,_StarStage.z);
                o.pos=UnityObjectToClipPos(float4(local,1));
                o.uv=float2(v.uv.x,1-v.uv.y);
                half3 base=GammaToLinearSpace(v.color.rgb);
                if (style==2 || style==4)
                {
                    base=lerp(base,base.bgr,_StarStage.w*.78);
                    base*=1-.32*_StarStage.w+.15*_StarStage.z;
                }
                // Different sections of the stage and seating see different parts of the panel.
                if (ABPFilmActive())
                    light = ABPFilmSpill(mul(unity_ObjectToWorld,float4(local,1)).xyz);
                half house = ABPHouseLight(style==2 || style==4 ? .11h : .036h);
                half3 tint=house*_VenueLighting.w + light*(style==2 || style==4 ? .62h : .32h) *
                    lerp(_VenueLighting.w,.88h,_ABPFilmImmersion);
                if (style==0 || style==1 || style==5)
                    tint+=half3(.51h,.24h,.07h)*_StarFinale.w*house*_VenueLighting.w;
                // Keep letterboxing black when the live surface is narrower or wider.
                if (style==6) tint=(1-_BroadcastLive)*_VenueLighting.w*house;
                o.rgb=base*tint*(gain*gain);
                #ifdef STARSEA_BOWL
                // One quad spans the entire rake, so interpolate distance before falloff.
                o.pool=(local*float3(sign(local.x),1,1)-StarTier(StarAim(local.x).zw))*.223;
                #else
                if ((style==1 || style==2) && local.y<1.2 && _HideScreenHousing<.5h && _StarSweepLeft.x>0)
                {
                    float2 aim=StarAim(local.x).xy;
                    float2 axis=lerp(aim,StarFloorLamp.xz,(local.y-.04)/(StarFloorLamp.y-.04));
                    float2 d=float2(abs(local.x),local.z)-axis;
                    half pool=saturate(1-dot(d,d)*.207);
                    half facing=saturate((local.y+.55)*1.64);
                    // Use the baked rim shading to keep the dark backs of heads in shadow.
                    half value=style==1 ? .037+dot(base,half3(2.75,2.34,1.58)) : .67;
                    o.rgb+=StarFloorLight*value*pool*pool*facing*StarPower()*house*_VenueLighting.w;
                }
                #endif
                return o;
            }
            half4 frag(Output i):SV_Target
            {
                #ifdef STARSEA_RIG
                UNITY_BRANCH if (i.shape > 0)
                    return half4(i.rgb*StarFlame(i.uv,i.shape),0);
                if (i.shape < 0) i.uv.x = .5+i.uv.x/i.shape;
                #endif
                half4 tex=tex2D(_MainTex,i.uv);
                half a=tex.a;
                half3 color=i.rgb*tex.rgb*(a*(.84h*a+.16h));
                #ifdef STARSEA_BOWL
                half pool=saturate(1-dot(i.pool,i.pool));
                half value=.039h+dot(tex.rgb,half3(1.47h,2.14h,1.18h));
                color+=StarTierLight*pool*pool*value*StarPower()*_VenueLighting.w*ABPHouseLight(.036h)*(1-_HideScreenHousing);
                #endif
                return half4(color,1-_Add);
            }
            ENDCG
        }
    }
}
