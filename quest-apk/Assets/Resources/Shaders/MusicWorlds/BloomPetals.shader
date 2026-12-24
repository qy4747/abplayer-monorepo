Shader "Hidden/ABPlayer/MusicWorlds/BloomPetals"
{
    Properties { _Role("Drift / arriving / leaving / cherry",Float)=0 }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            ZWrite Off Cull Off
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Bloom.cginc"
            float _Role;
            struct Input
            {
                float4 vertex:POSITION;
                float2 corner:TEXCOORD0;
                float4 seed:TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                float2 uv:TEXCOORD0;
                half4 tint:COLOR;
                half2 type:TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float4 s=v.seed;
                float3 origin=v.vertex.xyz;
                float t=MW_TIME, a=6.283*s.x;
                half3 c;
                float3 p;
                float roll, pitch, lengthScale, widthScale, opacity;
                float leaf=0, dust=0;
                if (_Role>2.5)
                {
                    // The crest travels faster than the individual petals it lifts.
                    float lag=1.76*frac(s.y+t*(.217+.13*s.z));
                    float x=lag*8.5-5.6;
                    float4 sound=bFlow(lag,.48);
                    float crest=bCrest(sound,B_AGE-lag,lag);
                    float energy=saturate(.73*smoothstep(.078,.89,sound.z)+.64*crest);
                    float spray=smoothstep(.17,.94,s.w);
                    float loft=smoothstep(.79,1,s.w);
                    opacity=smoothstep(.014,.18,lag)*(1-smoothstep(1.38,1.76,lag));
                    opacity*=max(smoothstep(s.w-.14,s.w+.19,energy)*energy,B_SURGE*loft);
                    if (opacity<.01) {o.pos=0;return o;}
                    float turn=lag*8.6-t*1.78;
                    float coil=turn+floor(s.x*3)*2.094;
                    float width=.04+.49*spray+.41*spray*crest;
                    float height=-.62+1.03*sound.y+.13*sound.z+.47*crest;
                    height+=.155*sin(turn)+.105*sin(x*.79+t*.53);
                    float3 path=float3(x,height,bDepth(x)+.27*cos(turn));
                    path+=float3(.18*cos(coil),.094*sin(coil),.195*cos(coil))*(.55+.88*energy);
                    path+=float3(.39*cos(a+turn),sin(a+turn)*.66,cos(a+turn))*width;
                    path.y+=loft*lag*(1.76-lag)*(3+2*s.z);
                    p=lerp(origin+bBough(origin).xyz,path,smoothstep(.024,.48+.17*s.z,lag));
                    roll=a+turn+t*(2.1+3*s.w);
                    pitch=t*(1.27+s.w*2.31)+s.y*8;
                    lengthScale=(.011+.016*s.z)*(.85+.38*crest+.34*spray+.56*loft);
                    widthScale=.59*lengthScale;
                    c=lerp(half3(.89,.067,.158),half3(1.59,.72,.56),frac(s.z*3.6));
                    c*=(.55+.48*abs(cos(pitch)))*(.85+.21*crest);
                    if(s.w<.21)
                    {
                        roll=-1.57+.29*cos(coil)+.14*cos(turn);
                        pitch=.35;
                        lengthScale=.022+.044*s.z;
                        widthScale=.006+.005*crest;
                        c=half3(1.64,.82,.34);
                        dust=1;
                    }
                }
                else if (_Role<.5)
                {
                    float radius=1.15+9*origin.x;
                    dust=step(.65,origin.y);
                    float3 start=float3(sin(a)*radius,-.62+.25*s.w,cos(a)*radius);
                    float front=B_AGE-bDelay(start.xz)-s.y*.38-.12;
                    float age=max(0,front);
                    float phase=frac(origin.z+t*(.046+s.w*.044));
                    float release=smoothstep(.02,.49,front)*(1-smoothstep(3.3,6.9,age));
                    release*=smoothstep(origin.y-.04,origin.y+.01,B_ACCENT*(.47+.34*_BloomScore.y));
                    float quiet=step(s.z,.21);
                    float drift=smoothstep(0,.2,phase)*(1-smoothstep(.83,1,phase));
                    drift*=saturate(.18+.74*MW_CHORUS+.52*_BloomScore.y);
                    opacity=lerp(release,drift,quiet)*(1-.92*B_WAIT);
                    float3 gust=float3((.22+s.z)*age+.52*sin(t*1.61+a),age*(1.24+2.82*s.w*B_ACCENT)-.51*age*age,
                        sin(2*a+age)*(.18+.34*age));
                    float3 wind=float3((phase-.5)*5+sin(t*.78+a),(.97-phase)*(1.7+4*s.z)+.33*sin(t*1.35+a),
                        .61*cos(t*.72+a));
                    p=start+lerp(gust,wind,quiet);
                    if (dust>.5)
                    {
                        p=start+float3(.32*cos(a+t),phase*(2.5+radius*.3)+.1*sin(a+t),.42*sin(t*.5+a));
                        float glint=mwHeard(.68+.32*s.w,radius*.056);
                        opacity=sin(phase*3.14159)*(.16+glint*.55+.35*MW_HIHAT+.25*MW_SNARE+.38*B_SURGE)*(.6+.4*cos(t*2+a));
                    }
                    if (opacity<.01) {o.pos=0;return o;}
                    roll=t*(2.1+s.z*2.4)+a;
                    pitch=t*(.84+1.6*s.w)+s.y*17;
                    lengthScale=lerp(.018+.036*origin.z,.014+.022*s.w,dust)*(1+.16*MW_SNARE+.14*MW_HIHAT);
                    widthScale=lengthScale*lerp(.67,1,dust);
                    float light=.74+.56*abs(sin(pitch))+.21*MW_HIGH+.24*MW_SNARE+.20*MW_CHORD_CHANGE;
                    c=lerp(bPigment(s.z)*light,half3(1.94,1.22,.45),dust);
                }
                else
                {
                    bool old=_Role>1.5;
                    float2 uv=origin.xy;
                    float3 twig=float3(origin.z,s.zw);
                    bool cherry=origin.z<0 && B_MR<.5;
                    if (origin.z<0) s.zw=frac(s.xy*float2(71.43,94.36));
                    float4 box=old ? _MW_ExtentOld : _MW_Extent;
                    float age=_MW_Line.x;
                    if (box.z<.5 || (old && age>2.9) || abs(uv.x-.5)>box.x+.01 || abs(uv.y-.5)>box.y+.01)
                        {o.pos=0;return o;}
                    half2 stroke=old ? tex2Dlod(_MW_PlateOld,float4(uv,0,1)).rg :
                        tex2Dlod(_MW_Plate,float4(uv,0,1)).rg;
                    if(stroke.x<.1 && (stroke.y<.21 || s.z>.105)) {o.pos=0;return o;}
                    // Narrow green leaves bridge the fine strokes. Bright petals light up in singing order.
                    leaf=step(stroke.x,.36)+step(.76,s.y);
                    leaf=saturate(leaf);
                    float along=(uv.x-.5)/max(.01,box.x)*.5+.5;
                    float n=old ? _BloomVerse.y : _BloomVerse.x;
                    float arc=n*2.39996+.55;
                    float spread=lerp(.825,1.13,smoothstep(6,18,box.w));
                    float yaw=.12+sin(arc)*.239;
                    if (B_MR<.5)
                    {
                        // Keep the entire line in the clearing beyond the rightmost branch.
                        spread=min(spread*(.91+.086*cos(arc*.7)),.42/max(.01,box.x));
                        float halfWidth=box.x*spread;
                        yaw=lerp(halfWidth-.135,min(.47,.794-halfWidth),.5+.5*sin(arc));
                    }
                    float x=uv.x-.5;
                    float angle=yaw+x*spread;
                    float radius=6.4+1.2*cos(arc)+.46*x*sin(arc)+.085*(s.w-.5);
                    float y=radius*(.228+.038*sin(arc*.74)+.119*x*cos(arc)+.14*x*x)+.046*sin(3*x+t*.68);
                    if (B_MR<.5) y+=radius*.061*smoothstep(.12,.85,sin(arc*1.6));
                    float3 home=float3(sin(angle)*radius,y+(uv.y-.5)*radius*spread*.255,cos(angle)*radius);
                    float settle=old ? 1 : smoothstep(0,.71,age-along*.22-s.x*.17);
                    if (cherry && !old) settle=smoothstep(0,.95+.27*along,age-s.x*.32);
                    float leave=old ? max(0,age-along*.26-s.z*.18) : 0;
                    float lift=1-settle;
                    float3 ground=float3(home.x*.76+1.26*(s.z-.5),-.66+.18*s.w,home.z*.76+.86*(s.y-.5));
                    p=lerp(home,ground,lift);
                    p.xz+=float2(sin(s.y*4+lift*4),cos(s.z*4+lift*6))*lift*settle*1.8;
                    if (cherry && lift>0)
                    {
                        float arch=4*settle*lift;
                        float3 start=twig+bBough(twig).xyz;
                        float3 stream=float3(0,.29+.53*s.y,bDepth(0)+.42*sin(a));
                        p=lerp(lerp(start,stream,settle),lerp(stream,home,settle),settle);
                        p+=float3(.32*sin(a),.39*sin(settle*6+a),-.51*s.w)*arch;
                    }
                    p+=float3(1.8*s.w+1.48*sin(a+leave),.13+3.3*s.y-.68*leave,2.2*(s.z-.7))*leave;
                    opacity=saturate(.6+stroke.x)*(1-smoothstep(.22,1.44,leave))*smoothstep(0,cherry?.041:.25,settle);
                    if (opacity<.01) {o.pos=0;return o;}
                    float sung=old ? 1 : smoothstep(along-.055,along+.045,_MW_Line.y);
                    roll=a+(lift+leave)*3.6+.18*sin(t*.78+a);
                    pitch=(leave+lift)*3.3+.34*cos(t+a);
                    float cell=radius*spread/300;
                    if (cherry && lift>0)
                    {
                        cell*=1+1.24*lift;
                        pitch=lerp(pitch,.79*cos(a+t*3),smoothstep(0,.4,lift));
                        leaf*=1-smoothstep(.07,.41,lift);
                    }
                    lengthScale=cell*lerp(.98,1.39,leaf)*(1+.26*min(1,leave));
                    widthScale=cell*lerp(.76,.39,leaf);
                    half3 bloom=lerp(half3(1.34,.44,.173),half3(1.82,1.36,.819),sung*.83+.17*s.w);
                    c=lerp(bloom,half3(.55,.47,.168)+s.w*half3(.63,.35,.21),leaf);
                    // Keep a whole line in silhouette when it crosses the sun.
                    float sunward=(sin(arc) < -.43 && B_MR < .5) ? 1 : 0;
                    half3 silhouette=lerp(half3(.116,.004,.031),half3(.012,.026,.032),leaf);
                    silhouette+=half3(.15,.026,.008)*step(.73,s.x)*sung;
                    c=lerp(c,silhouette,sunward);
                    c=lerp(c,bPigment(s.z),min(1,leave+lift)*.86);
                    if (cherry) c=lerp(c,half3(1.58,.73,.79),lift);
                }
                p+=(bHand(p,_MW_HandL)+bHand(p,_MW_HandR))*1.8;
                float3 look=p/max(.001,length(p));
                float3 right=normalize(cross(float3(0,1,.00013),look));
                float3 up=cross(look,right);
                float3 u=cos(roll)*right+sin(roll)*up;
                float3 axis=cos(roll)*up-sin(roll)*right;
                float3 across=u*cos(pitch)+look*sin(pitch);
                float3 vertex=p+v.corner.x*across*widthScale+v.corner.y*axis*lengthScale;
                o.pos=UnityObjectToClipPos(float4(vertex,1));
                o.uv=v.corner;
                o.type=half2(leaf,dust);
                o.tint=half4(c,opacity*smoothstep(.75,1.56,length(p))*MW_FADE);
                return o;
            }
            half4 frag(Output i):SV_Target
            {
                float2 v=i.uv;
                float x=v.x*(1.09-.32*v.y);
                float2 q=float2(x,v.y+.18*max(0,1-abs(v.x)*4)*saturate(v.y));
                float d=lerp(dot(q,q),abs(v.x)+v.y*v.y,i.type.x);
                float alpha=saturate((1-d)/max(.07,fwidth(d))+.26);
                half3 c=i.tint.xyz*(.82+.23*v.y+.18*abs(v.x)+.095*cos(x*9));
                float halo=saturate(1-dot(v,v));
                alpha=lerp(alpha,halo*halo*halo,i.type.y)*i.tint.a;
                half dustKeep = (B_MR > .5 && _ABP_StraightAlpha > .5) ? .85 : 0.0;
                return half4(c*alpha,alpha*lerp(1-i.type.y,1,dustKeep));
            }
            ENDCG
        }
    }
}
