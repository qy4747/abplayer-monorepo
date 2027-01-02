Shader "Canton/Salon"
{
    Properties
    {
        _Map ("Material", 2D) = "white" {}
        _Light ("Irradiance", 2D) = "white" {}
        _Room ("Reflection", Cube) = "black" {}
        _Kind ("Finish", Float) = 0
        _Probe ("Reflection strength", Float) = 0
        _Z ("Write depth", Float) = 1
        _Dst ("Destination", Float) = 0
        _Cull ("Faces", Float) = 2
        _HideScreenHousing ("Hide fixed screen housing", Float) = 0
        _ScreenHousingMin ("Housing min", Vector) = (-1.638,.592,3.005,0)
        _ScreenHousingMax ("Housing max", Vector) = (1.638,2.468,3.083,0)
        _West ("Left slab", Vector) = (0,0,1,1)
        _East ("Right slab", Vector) = (0,0,1,1)
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Pass
        {
            Blend One [_Dst]
            Cull [_Cull]
            ZWrite [_Z]
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex VS
            #pragma fragment PS
            #pragma multi_compile_instancing
            // Unmarked materials retain the original _Kind dispatch for built-in venues.
            #pragma multi_compile_local __ SALON_SOLID SALON_ONYX SALON_COUNTER
            #include "UnityCG.cginc"
            #include "Assets/ABPlayerSceneKit/ABPScene.cginc"
            sampler2D _Map, _Light;
            samplerCUBE _Room;
            float _Kind;
            half _HideScreenHousing;
            float4 _ScreenHousingMin, _ScreenHousingMax;
            float4 _West,_East;
            half _Probe;
            struct Input {
                float4 p:POSITION;
                half3 n:NORMAL;
                half4 color:COLOR;
                float2 uv:TEXCOORD0;
                float2 lm:TEXCOORD1;
                float4 baked:TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Interp {
                float4 clip:SV_POSITION;
                float4 maps:TEXCOORD0;
                float3 pos:TEXCOORD1;
                half3 n:TEXCOORD2;
                half4 color:TEXCOORD3;
                half4 baked:TEXCOORD4;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Interp VS(Input v) {
                Interp o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Interp,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                // Collapse complete triangles before rasterization, including the legacy metal trim.
                if(_HideScreenHousing>.5h && (_Kind==7 || (_Kind==0 && abs(v.baked.w+.73)<.002)) &&
                   all(v.p.xyz>=_ScreenHousingMin.xyz) && all(v.p.xyz<=_ScreenHousingMax.xyz)){
                    o.clip=float4(0,0,-2,1);
                    return o;
                }
                o.maps=float4(v.uv,v.lm);
                o.pos=v.p.xyz;
                o.n=v.n;
                o.color=v.color;o.baked=v.baked;
                #if !defined(SALON_SOLID) && !defined(SALON_ONYX)
                if(_Kind==17) {
                    // Project reflected props onto the glass per eye. Keep their depth order within its top millimetre.
                    float3 eye=mul(unity_WorldToObject,float4(_WorldSpaceCameraPos,1)).xyz;
                    o.pos.y=1.15-o.pos.y;
                    o.clip=UnityObjectToClipPos(float4(o.pos,1));
                    float3 contact=lerp(eye,o.pos,(eye.y-.575)/max(.001,eye.y-o.pos.y));
                    float3 layer=lerp(contact,eye,.0015*exp2((o.pos.y-.575)*9));
                    float4 screen=UnityObjectToClipPos(float4(layer,1));
                    o.clip.z=screen.z*o.clip.w/max(.001,screen.w);
                    return o;
                }
                #endif
                o.clip=UnityObjectToClipPos(v.p);
                return o;
            }
            half3 probe(float3 p,float3 r,half rough) {
                const float3 center=float3(0,1.17,1.1);
                float3 edge=lerp(float3(-2.875,0,-.8),float3(2.875,2.85,3.14),step(0,r));
                float3 travel=(edge-p)/(r+1e-6);
                float3 q=p+r*max(.03,min(travel.x,min(travel.y,travel.z)))-center;
                half3 a=texCUBElod(_Room,float4(q,1+rough*6.7)).rgb;
                return (a+a*a*a*.85h)*_Probe;
            }
            half3 weave(float2 uv,half w) {
                float2 p=frac(uv)-.5;
                half k=dot(p,p);
                return lerp(.15h,1.0h,smoothstep(.07h-w,.14h+w,k));
            }
            half3 tableFilm(float3 p,float3 ray) {
                float facing=-dot(ray,_ABPFilmFront.xyz);
                if(facing<=.001 || p.z<=0)return 0;
                float travel=p.z/facing;
                float2 hit=p.xy+travel*float2(dot(ray,_ABPFilmRight.xyz),dot(ray,_ABPFilmUp.xyz));
                float2 uv=.5+.5*hit*float2(_ABPFilmUp.w,1);
                // Use the same angular blur at either host mirror resolution.
                float blur=.0015+.0014*travel;
                float2 margin=min(uv,1-uv);
                UNITY_BRANCH if(any(margin<=-5*blur))return 0;
                half2 edge=smoothstep(-5*blur,5*blur,margin);
                float lod=log2(max(1,blur*_ABPSceneMirrorInfo.x));
                half3 film=tex2Dlod(_ABPSceneMirror,float4(saturate(uv),0,lod)).rgb;
                return film*(_ABPFilmFront.w*edge.x*edge.y*saturate(facing*6)*smoothstep(0,.15,travel));
            }
            half4 PS(Interp i):SV_Target {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float3 eye=mul(unity_WorldToObject,float4(_WorldSpaceCameraPos,1)).xyz;
                float3 v=normalize(i.pos-eye);
                float3 n=normalize(i.n);
                float2 uv=i.maps.xy;
                #if defined(SALON_COUNTER)
                    int k=17;
                #elif defined(SALON_ONYX)
                    int k=5;
                #else
                    int k=(int)_Kind;
                #endif
                half exposure=_ABPSceneMedia.z;
                UNITY_BRANCH if(k==7){
                    if(i.baked.w>=0) {
                        half standby=1-saturate(_ABPSceneMedia.x+_ABPSceneMedia.y);
                        UNITY_BRANCH if(standby<=0)return half4(0,0,0,1);
                        return half4(tex2D(_Map,uv).rgb*(1.19h*exposure*standby),1);
                    }
                    k=0;
                }
                UNITY_BRANCH if(k==6){
                    float2 sc=float2(.69-.61*atan2(v.z,-v.x),.484+.95*v.y);
                    half3 city=tex2D(_Map,saturate(sc)).rgb;
                    return half4((city*1.48h+probe(i.pos,reflect(v,n),.061h)*.103h)*exposure*ABPHouseLight(.36h),1);
                }
                #if !defined(SALON_SOLID)
                float3 actual=i.pos;
                float2 st=0;
                bool east=false;
                if(k==17){
                    clip(eye.y-.58);
                    actual.y=1.15-actual.y;
                    i.pos=lerp(eye,i.pos,(eye.y-.575)/max(.001,eye.y-i.pos.y));
                    east=i.pos.x>.162;
                    st=(i.pos.xz-float2(east?1.029:-.705,1.173))/float2(1.514,.849)+.5;
                    clip(.499-abs(st-.5));
                }
                if((k==5||k==17) && i.pos.y>.574) {
                    float2 corner=max(0,abs(float2(abs(i.pos.x-.162)-.867,i.pos.z-1.173))-float2(.675,.3425));
                    clip(.0821*.0821-dot(corner,corner));
                }
                #endif
                half3 light=i.baked.rgb;
                if(i.maps.z>0){
                    half3 b=tex2D(_Light,i.maps.zw).rgb;
                    light=4*b*b;
                }
                half3 tint=i.color.rgb;
                half metal=step(i.baked.w,-.001h);
                half polish=abs(i.baked.w),rough=1-polish;
                half glow=i.color.w;
                half dim=ABPHouseLight(.14h);
                half3 pigment=1;
                half3 item=0;
                half coverage=0;
                #if !defined(SALON_SOLID) && !defined(SALON_ONYX)
                UNITY_BRANCH if(k==17) {
                    coverage=.36h*saturate(1-(actual.y-.575)*2.3h);
                    UNITY_BRANCH if(coverage>0) {
                        float3 incoming=v;incoming.y=-v.y;
                        half3 mirrored=probe(actual,reflect(incoming,n),rough);
                        item=tint*(light*(1-metal*.72h)+glow)+mirrored*lerp(.12h,tint,metal);
                        if(glow<0) {
                            item=mirrored+half3(.04,.03,.02);
                            coverage*=.36h;
                        }
                    }
                    float4 region=east?_East:_West;
                    half3 b=tex2D(_Light,region.xy+st*region.zw).rgb;
                    light=4*b*b;
                    uv=east?1-st*float2(.72,.78):st*float2(.78,.837);
                    k=5;n=float3(0,1,0);tint=half3(1,.905,.823);glow=.089;
                    polish=.95;rough=.05;metal=0;
                }
                #endif
                if(k>=1 && k<=4 || k==14 || k==16){
                    float2 tile=(k==1||k==14)?float2(0,.5):(k==2||k==16)?float2(.5,.5):k==3?0:float2(.5,0);
                    float2 tc=tile+.006+.488*(1-abs(frac(uv*.5)*2-1));
                    pigment=tex2Dgrad(_Map,tc,.49*ddx(uv),.49*ddy(uv)).rgb;
                    if(k==4 || k==1 || k==14) {
                        float2 heights=float2(tex2D(_Map,tc+float2(.00065,0)).g,tex2D(_Map,tc+float2(0,.00065)).g)-pigment.g;
                        float3 t=normalize(abs(n.y)<.9?cross(n,float3(0,1,0)):float3(1,0,0));
                        n=normalize(n+(heights.x*t+heights.y*cross(n,t))*(k==4?1.48:.44));
                    }
                    if(k==3)pigment=pow(pigment,.8);
                    if(k==1) {
                        float2 local=uv-1;
                        float2 stitch=abs(local);
                        float fold=sin(51*local.x+13*local.y)*sin(17*local.x-6*local.y);
                        float crease=smoothstep(.59,.99,stitch.y)*saturate(.78-stitch.x);
                        pigment*=1+.11*fold*crease;
                    }
                }
                if(k==5||k==8)pigment=tex2D(_Map,uv).rgb;
                if(k==5)pigment*=.25h+.96h*pigment.g;
                if(k==9||k==10) {
                    float2 q=k==9?uv*float2(126,88):float2(uv.x+uv.y,uv.x-uv.y)*32;
                    float freq=max(length(ddx(q)),length(ddy(q)));
                    pigment=lerp(weave(q,min(.1,freq*.25)),.58h,saturate(freq*1.18));
                    if(k==9) {
                        float d=length((uv-float2(.40,.54))*float2(1.44,1));
                        pigment*=.77h+.18h*smoothstep(.32,.36,d)-.15h*smoothstep(.21,.29,d);
                    }
                    if(k==10) n=normalize(n+.115*sin(q.x*6.283)*cos(q.y*6.283)*(1-saturate(freq)));
                }
                if(k==13) {
                    float2 patch=float2(tint.r>.5?.009:.509,.509);
                    pigment=tex2D(_Map,patch+.241*uv).rgb;
                    tint=tint.r>.5?half3(1.45,1.5,1.56):half3(.82,.87,.86);
                }
                if(k==15 && tint.r>.78) {
                    float2 patch=float2(tint.g>.2?.508:.008,.008);
                    pigment=tex2D(_Map,patch+.48*uv).rgb;
                    tint=1.38;
                }
                tint*=pigment;
                float3 r=reflect(v,n);
                half edge=1-saturate(dot(-v,n));
                half edge2=edge*edge;
                half rim=edge2*edge2*edge;
                half3 spec=lerp(half3(.045,.044,.042),tint,metal);
                half3 reflected=probe(i.pos,r,rough);
                float3 key=normalize(float3(i.pos.x<0?-1.02:1.02,2.8,1.84)-i.pos);
                float3 fill=normalize(float3(0,2.8,-.2)-i.pos);
                float polish2=(float)polish*polish;
                float focus=10+polish2*polish2*330;
                half glint=pow(saturate(dot(key,r)),focus)+pow(saturate(dot(fill,r)),focus*.6);
                reflected+=glint*half3(2.15,1.65,1.21)*polish;
                half3 color=tint*(light*(1-metal*.61h)+glow);
                if(metal>.5)color+=half3(.048,.038,.027)*polish*(1.2h-rough)*saturate(5*tint.r);
                half3 fresnel=lerp(spec,1,rim)*saturate(1.35h*polish);
                if(k==5)fresnel+=.122h;
                color+=reflected*fresnel;
                if(k==4||k==12)color+=light*half3(.083,.055,.031);
                if(k==12)color+=half3(.07,.06,.043)*pow(saturate(cos(169.65*uv.x)),4);
                if(k==1||k==13)color+=tint*(rim*.18h+glint*.19h);
                if(k==10)color+=pigment*(.058h+.13h*rim+.11h*glint);
                if(k==0 && i.pos.y>2.84 && n.y<-.91) {
                    float4 dz=abs(i.pos.z-float4(-.23,.33,2.28,2.69));
                    float d=min(min(dz.x,dz.y),min(dz.z,dz.w));
                    color+=half3(.21,.091,.038)*exp2(-d*15)*saturate((1.91-abs(i.pos.x))*8);
                }
                if(k==11){
                    color=reflected*(.31h+rim*.6h-glow)+half3(.027,.024,.019)*light;
                    color-=glow*(.045h+.17h*rim)*half3(1,.82,.59);
                }
                color=lerp(color,item,coverage);
                color*=dim*exposure;
                UNITY_BRANCH if(ABPFilmActive()) {
                    float3 world=mul(unity_ObjectToWorld,float4(i.pos,1)).xyz;
                    float3 normal=UnityObjectToWorldNormal(n);
                    float3 p=ABPFilmCoords(world);
                    half3 diffuse=ABPFilmDiffuse(world,normal);
                    if(k==11) {
                        // Multiple transparent facets overlap in a single tumbler.
                        half bevel=saturate(3*abs(n.y)*(1-abs(n.y))-glow);
                        color+=diffuse*(.055h+.32h*rim+.13h*bevel)+ABPFilmSheen(world,normal,.1)*(.04h+.32h*rim+.22h*bevel);
                    } else {
                        bool prop=i.maps.w<0 && k!=5;
                        float2 local=float2(p.x*.88,(prop?0:p.y*.47)+.18*dot(normal,_ABPFilmUp.xyz));
                        float3 toFilm=normalize(_ABPFilmOrigin.xyz-world);
                        float cosine=dot(normal,toFilm);
                        float reach=smoothstep(-.45,.5,p.z)*(.045+.20*saturate(cosine))/(1+.19*dot(p,p));
                        half3 film=ABPFilmSample(local,.45);
                        half3 response=lerp(tint,tint*.28h+.072h,metal);
                        color+=(diffuse*.75h+film*reach)*response;
                        UNITY_BRANCH if(prop) {
                            half shine=saturate(dot(UnityObjectToWorldDir(r),toFilm));
                            shine*=shine;
                            shine*=shine;
                            half3 body=lerp(tint*(.60h+.40h*cosine),.04h+(.08h+.45h*tint.g)*edge*edge,metal);
                            half gloss=(shine*shine+.25h*rim)*lerp(.35h*polish,.85h,metal);
                            if(k==10)gloss*=.18h+1.38h*pigment.g;
                            color+=film*(-i.maps.w)*(body+gloss);
                        }
                        UNITY_BRANCH if(k==5 && i.pos.y>.574 && _ABPSceneMirrorInfo.w>.5 && coverage*3.8h<1)
                            color+=tableFilm(p,UnityObjectToWorldDir(r))*(.065h+.12h*rim)*(1-saturate(coverage*3.8h));
                        else if(k==0 && metal>.5h && tint.b>.5h)
                            color+=ABPFilmSheen(world,normal,.32h*rough)*fresnel*.35h;
                    }
                }
                return half4(color,1);
            }
            ENDCG
        }
    }
}
