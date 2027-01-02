Shader "ABPlayer/Screening Room"
{
    Properties
    {
        _MainTex ("Fabric", 2D) = "gray" {}
        _VenueLighting ("Room exposure", Vector) = (0,0,0,1)
        _House ("House lights", Float) = 1
        _HideScreenHousing ("Hide fixed screen housing", Float) = 0
        _ScreenHousingMin ("Screen housing min", Vector) = (0,0,0,0)
        _ScreenHousingMax ("Screen housing max", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Pass
        {
            Cull Back ZWrite On
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            #include "../EnvironmentFilmLight.cginc"
            sampler2D _MainTex;
            half4 _VenueLighting;
            half _House, _HideScreenHousing;
            float4 _ScreenHousingMin, _ScreenHousingMax;
            struct Attributes
            {
                float4 p : POSITION;
                float3 n : NORMAL;
                half4 c : COLOR;
                float4 st : TEXCOORD0;
                float4 light : TEXCOORD1;
                float4 response : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 p : SV_POSITION;
                float3 world : TEXCOORD0;
                half3 n : TEXCOORD1;
                float4 st : TEXCOORD2;
                half4 light : TEXCOORD3;
                half3 base : TEXCOORD4;
                half3 bounce : TEXCOORD5;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes a)
            {
                Varyings o;
                UNITY_SETUP_INSTANCE_ID(a);
                UNITY_INITIALIZE_OUTPUT(Varyings,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                if(_HideScreenHousing > .5h && a.c.a < .5h &&
                    all(a.p.xyz >= _ScreenHousingMin.xyz) &&
                    all(a.p.xyz <= _ScreenHousingMax.xyz))
                {
                    o.p=float4(0,0,-2,1);
                    return o;
                }
                o.p=UnityObjectToClipPos(a.p);
                o.world=mul(unity_ObjectToWorld,a.p).xyz;
                o.n=UnityObjectToWorldNormal(a.n);
                o.st=a.st;
                o.light=a.light;
                o.base=GammaToLinearSpace(a.c.rgb);
                o.bounce=0;
                UNITY_BRANCH if(ABPFilmActive())
                {
                    half3 bl=ABPFilmSample(float2(-.5*_ABPFilmRight.w,-.5),1.4);
                    half3 br=ABPFilmSample(float2( .5*_ABPFilmRight.w,-.5),1.4);
                    half3 tl=ABPFilmSample(float2(-.5*_ABPFilmRight.w, .5),1.4);
                    half3 tr=ABPFilmSample(float2( .5*_ABPFilmRight.w, .5),1.4);
                    half3 avg=.25h*(bl+br+tl+tr);
                    half3 direct=a.response.x*bl+a.response.y*br+a.response.z*tl+a.response.w*tr;
                    // Scale the baked aperture by the fraction covered by the actual film.
                    half fill=saturate(min(_ABPFilmRight.w*.5625,1.77778*_ABPFilmUp.w));
                    float3 q=ABPFilmCoords(o.world);
                    half3 indirect=lerp(avg,lerp(bl+tl,br+tr,saturate(.5+.24*q.x))*.5h,.53h);
                    half energy=.039h+.181h/(1+.43h*dot(q,q));
                    o.bounce=fill*(direct*1.36h+indirect*energy);
                }
                return o;
            }
            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                half exposure=_VenueLighting.w;
                half nap=i.st.z, gloss=i.st.w;
                half house=_House;
                if(gloss<0)
                    return half4(i.base*(-gloss)*exposure*lerp(gloss>-.9 ? .22h:.029h,1,house),1);

                float2 uv=i.st.xy;
                half4 grain=tex2D(_MainTex,uv*lerp(3.3h,1.57h,step(1.12h,nap)));
                half4 drift=tex2D(_MainTex,uv*.536+uv.yx*float2(-.19,.19));
                half fuzz=clamp(nap,0,1.34h);
                half fleck=(grain.r-.5h)*1.05h+(grain.g-.5h)*.32h+(grain.b-.5h)*.25h;
                if(nap>1.7h)
                    fleck=.75h*(grain.b-.5h)+.82h*(grain.r-.5h)+.09h*sin(uv.x*218);
                else if(nap>1.1h)
                    fleck+=.13h*max(0,(grain.g-.65h)*3)+.23h*(grain.b-.5h);
                half finish=1+(nap<0 ? (grain.a-.5h)*.67h :
                    fuzz*(fleck+.12h*(drift.r-.5h)+.08h*(drift.g-.5h)));
                half3 n=normalize(i.n);
                half3 v=normalize(_WorldSpaceCameraPos-i.world);
                half rim=1-saturate(dot(v,n));
                // Grazing light reveals the fine silver edge of cut pile.
                half fibre=fuzz*rim*rim*(.41h+.27h*grain.r);
                half ao=i.light.x;
                half3 ambient=half3(.111,.115,.131)*(.93+.27*n.y);
                half3 warm=half3(1,.823,.657);
                half3 bulbs=warm*(i.light.y+i.light.z);
                half3 room=(ambient*ao+bulbs*(.13+.87*ao))*house;
                // Local bounce off the recessed lights gives the weave a rim on steep surfaces.
                room+=half3(.035,.034,.035)*house*ao*rim;
                room+=half3(1,.641,.352)*(i.light.w*lerp(.12,1,house))*(.32+.68*ao);
                half3 colour=(room*exposure+i.bounce*(.19+.81*ao))*i.base*finish*(1+fibre);
                colour+=fibre*ao*(.22h*i.bounce+.053h*exposure*house);
                UNITY_BRANCH if(gloss>.12h)
                {
                    half3 r=reflect(-v,n);
                    half strip=smoothstep(.67,.97,r.y)+.31*smoothstep(.33,.59,abs(r.x))+.1;
                    colour+=gloss*gloss*ao*house*exposure*(.046+.38*rim*rim)*strip;
                    UNITY_BRANCH if(ABPFilmActive())
                        colour+=gloss*gloss*ao*(.12+.35*rim)*ABPFilmSheen(i.world,n,.49-.33*gloss);
                }
                // Roll off highlights in the room only. The player owns its own colour transform.
                return half4(colour/(1+.52h*colour),1);
            }
            ENDCG
        }
    }
}
