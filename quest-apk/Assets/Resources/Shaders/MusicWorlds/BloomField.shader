Shader "Hidden/ABPlayer/MusicWorlds/BloomField"
{
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Cull Off ZWrite On
            AlphaToMask On
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Bloom.cginc"

            struct Input
            {
                float4 root:POSITION;
                float4 seed:TEXCOORD0;
                float4 blade:TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Output
            {
                float4 pos:SV_POSITION;
                half4 color:COLOR;
                float4 uv:TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 p=v.root.xyz;
                float dist=max(.01,length(p.xz));
                float2 inward=-p.xz/dist;
                float3 side=float3(-inward.y,0,inward.x);
                float h=v.blade.y, w=v.blade.x, a=v.blade.z, kind=v.blade.w;
                float rnd=v.seed.x, clump=v.seed.z;
                float species=floor(v.seed.w*.5);
                float spot=v.seed.w-2*species;
                float t=MW_TIME, delay=bDelay(p.xz), front=B_AGE-delay;
                float4 sound=bFlow(delay,frac(spot*4.0+.26*clump));
                float open=bPopulation(front);
                float sun=saturate(dot(-inward,float2(-.475,.88)));
                float back=pow(sun,6);
                float swell=bCrest(sound,front,delay);
                float roll=dot(p.xz,float2(.94,.54));
                float wind=sin(roll-t*1.63)+.56*sin(roll*2.3+t*.84+p.z);
                float light=saturate(.34+spot*.62+.12*wind+.16*swell+.14*B_SURGE+.16*MW_SNARE+.16*MW_CHORD_CHANGE+.10*MW_MELODY);
                float fog=1-exp2(-max(0,dist-2)*.046);
                half3 color=0;
                float2 uv=float2(w,h);
                half alpha=1;
                float area=smoothstep(1,7,dist);
                if (B_MR>.5 && dist>3.5) { o.pos=float4(0,0,0,1);return o; }
                if (kind<.5)
                {
                    if (B_MR>.5) { o.pos=float4(0,0,0,1);return o; }
                    uv=p.xz;
                    color=lerp(half3(.009,.031,.027),half3(.055,.097,.049),light);
                    color*=.62+.46*back;
                    p.y-=.016;
                }
                else
                {
                    float2 dir=float2(cos(a),sin(a));
                    float pressure=(.22*sound.z+.65*swell)*(1-.45*B_WAIT);
                    float lean=(.044*wind+.044*sin(roll*.65-t*1.2))*(1-.86*B_WAIT)+pressure;
                    lean*=lerp(.68,1,smoothstep(.68,2.4,dist));
                    float2 downwind=normalize(float2(1,clamp(.228*min(p.x,0)-.37*cos(.72*p.x+.36),-1,1)));
                    float3 neck = p + float3(0,1,0);
                    if (B_MR>.5) neck *= float3(.74,.85,.74);
                    float3 hand=bHand(neck,_MW_HandL)+bHand(neck,_MW_HandR);
                    float2 offset=lean*downwind;
                    float growth=smoothstep(rnd*.42,.55+rnd*.45,B_GROW);
                    float scale=.32+.46*growth+.11*B_WAIT+.19*open;
                    float rank=frac(rnd*19.123)*.92+clump*.08;
                    // Select the new cohort once. Thresholding the moving wave itself
                    // would snap every individual flower open within a frame or two.
                    float2 cohort=smoothstep(-.031,.018,.076+.97*_BloomScore.xy-rank);
                    float begin=frac(rnd*91.52)*.14-.078;
                    float hinge=smoothstep(begin,begin+1.41-.88*B_ACCENT,front);
                    float reveal=lerp(cohort.x,cohort.y,hinge);
                    if (kind<1.5)
                    {
                        // A tuft bends from its root. The same wind reaches a flower's neck above it.
                        float size=(.32+.13*area+.34*rnd)*v.seed.y*(.68+.32*scale);
                        p.y+=size*h*(1-.59*lean*lean*h);
                        p.xz+=h*h*(offset*size+hand.xz*1.4+dir*(rnd-.36)*.44)+
                            float2(dir.y,-dir.x)*w*(.007+.022*area+.012*rnd)*(1-h*.86);
                        color=lerp(half3(.002,.008,.014),half3(.016,.085,.064),h);
                        color+=half3(.165,.125,.039)*clump*clump*h*h*light;
                        color+=half3(.44,.235,.1)*pow(h,4)*back*(.21+.58*light);
                        color*=.55+.65*rnd;
                        color*=.35+.88*light+.44*swell;
                    }
                    else
                    {
                        float band=sound.r;
                        float stalk=v.seed.y*(.994+.066*sound.z+.055*B_WAIT)*scale;
                        float size=(.052+.078*frac(7.1*rnd))*v.seed.y;
                        float azimuth=rnd*6.283;
                        float stage=frac(13.78*rnd);
                        bool daisy=species==1, poppy=species==2;
                        if (daisy) { size*=.85; stalk*=.91; }
                        if (poppy) { size*=.91; stalk*=1.04; }
                        float2 bend=offset*stalk*.78+hand.xz*1.65+.19*float2(cos(azimuth),sin(azimuth));
                        stalk*=1-.36*lean*lean;
                        size*=.72+.28*smoothstep(.82,2.1,dist);
                        float local=(.065+.12*growth+.055*band)*smoothstep(.92,.1,rank)+.076*B_WAIT;
                        float bloom=lerp(local, .87+.13*band, reveal);
                        bloom=lerp(bloom,1,saturate(dot(hand,hand)*9));
                        size*=.47+.53*bloom;
                        if (kind<3.5)
                        {
                            float leaf=kind>2.5;
                            float s=leaf>.5 ? .34+.24*stage+.17*h : h;
                            p.xz+=bend*s*s;
                            p.y+=s*stalk;
                            if (leaf>.5)
                            {
                                p.xz+=dir*h*size*2.29+float2(-dir.y,dir.x)*w*size*(.035+.179*sin(3.06*h));
                                p.y+=size*(.29*sin(3.6*h)+.61*h);
                            }
                            else p+=side*w*(.006+.004*area)*(1.17-.54*h);
                            color=lerp(half3(.002,.009,.011),half3(.038,.104,.042),s*light);
                            color+=half3(.16,.088,.017)*back*s;
                        }
                        else
                        {
                            p.xz+=bend;
                            p.y+=stalk;
                            float slope=.28+.55*stage;
                            float3 normal=normalize(float3(inward.x*slope+.73*offset.x+.26*sin(azimuth),
                                .46+.44*frac(rnd*31),inward.y*slope+.73*offset.y+.26*cos(azimuth)));
                            float3 right=normalize(cross(float3(0,1,0),normal));
                            float3 up=cross(normal,right);
                            float hue=clump*.54+.46*frac(rnd*97.3);
                            color=bPigment(hue);
                            if (daisy) color=lerp(half3(.91,.714,.53),half3(1.21,1.29,1.36),stage);
                            if (poppy) color=lerp(half3(.63,.012,.064),half3(1.18,.094,.046),stage);
                            if (kind<4.5)
                            {
                                // Cup into a bud, then unfold each petal around its own hinge.
                                float flutter=sin(a*5.1+azimuth);
                                float arc=.063+bloom*(1.575+.27*flutter+.045*wind+.085*swell);
                                if (daisy) arc+=bloom*(.22+.14*flutter);
                                if (poppy) arc-=bloom*(.28-.12*flutter);
                                float3 ray=right*dir.x+up*dir.y;
                                float3 across=up*dir.x-right*dir.y;
                                float width=sin(h*2.6+.08)*(.28+.153*bloom);
                                float radius=.107+h*sin(arc)*(1+.104*flutter)-.083*w*w*h*h*bloom+.16*(1-bloom)*sin(h*3.7);
                                float cup=h*cos(arc)+bloom*(.26*h*h-.16*sin(3.14*h)+.117*w*w*h+.08*flutter*h*h);
                                if (daisy)
                                {
                                    width=.16*sqrt(saturate(1-abs(h-.58)*1.64));
                                    radius+=(.12+.082*flutter)*h*bloom;
                                    cup-=(.23+.11*flutter)*h*h*bloom;
                                }
                                if (poppy)
                                {
                                    width=(.043+.521*sin(h*1.98))*(.55+.45*bloom);
                                    cup+=bloom*(.112*w*w+.128*sin(3*a+w*4+h*5)*h);
                                    radius+=bloom*(.105*cos(w*4+a*2)*h-.197*w*w*h);
                                }
                                p+=size*(ray*radius+across*w*width+normal*cup);
                                float rim=daisy ? saturate(h*2.4+.24) : poppy ? smoothstep(.08,.46,h) : h;
                                color*=lerp(half3(.108,.044,.112),half3(.88,1.04,1.04),rim);
                                color*=.31+.45*bloom+.24*flutter+.095*w+.18*swell;
                                color*=.69+.53*frac(rnd*5.35);
                                color+=half3(.39,.27,.177)*h*h*(.34+back)*(poppy?.36:1);
                                color=lerp(half3(.031,.069,.013),color,saturate(1.46*bloom+h*.63));
                            }
                            else if(kind<5.5)
                            {
                                uv.y=h*2-1;
                                p+=size*((daisy?.304:.236)*(right*w+up*uv.y)*smoothstep(.36,.8,bloom)+normal*.052);
                                color=half3(1.31,.545,.021);
                                if (poppy) color=half3(.048,.016,.047);
                                if (daisy) color=half3(1.54,.77,.082);
                            }
                            else if(kind<6.5)
                            {
                                // Beyond the articulated flowers a single small corolla is enough.
                                uv.y=h*2-1;
                                p+=(side*w+float3(0,.67,0)*uv.y)*size*(.76+dist*.016)*bloom;
                                color*=.45+.16*back;
                            }
                            else if(kind<7.5)
                            {
                                float plume=.09+.165*stage;
                                p+=float3(bend.x*.88,1,bend.y*.88)*(h*plume)+side*w*plume*.137;
                                color=lerp(half3(.18,.21,.045),half3(1.08,.79,.37),h*.44+.23*light+.35*back);
                                color*=.43+.72*back+.42*band;
                            }
                            else
                            {
                                // Paired florets spiral up a slender spire, opening from below.
                                float radius=(.022+.022*stage)*(1-.63*a)*(.51+.58*smoothstep(a*.68,.84,bloom));
                                float unit=(.217+.144*stage);
                                float level=unit*(a+.167*(h-.5)+w*.032*cos(27*a+azimuth));
                                p+=float3(bend.x,1,bend.y)*level+side*radius*(w+.236*sin(28*a+azimuth));
                                color=lerp(half3(.096,.047,.24),half3(.63,.36,.81),saturate(a+.25*h));
                                color*=.87+.23*sin(22*a+azimuth);
                                color=lerp(half3(.05,.132,.066),color,smoothstep(.09,.56,bloom));
                                color*=.8+back*.41;
                                uv.y=2*h-1;
                            }
                            color*=.37+light*.51+back*.41;
                            color+=clamp(_MW_ColorA.rgb,0,1)*.038*bloom;
                        }
                    }
                    // Tilted tips catch the low sun along the moving front.
                    color+=half3(.71,.378,.11)*swell*swell*(.17+.62*back+.21*spot)*
                        (kind<3.5 ? h*h : .41);
                    if (B_MR>.5)
                    {
                        p.y=-1.15+.626*(p.y+1.55);
                        p.xz*=.74;
                        alpha=(1-smoothstep(2,3.3,dist))*smoothstep(-1.21,-.84,p.y);
                    }
                }
                half3 air=bAir(.25+.64*back);
                color=lerp(color*(.54+.42*B_GROW+.19*B_SURGE),air*.77,fog*.82);
                color+=half3(.26,.098,.033)*back*back*lerp(.07,.42,light)*saturate(dist*.186);
                o.color=half4(color*MW_FADE,alpha);
                o.uv=float4(uv,kind,open);
                o.pos=UnityObjectToClipPos(float4(p,1));
                return o;
            }

            half4 frag(Output i):SV_Target
            {
                half4 c=i.color;
                half k=i.uv.z;
                float2 uv=i.uv.xy;
                if (k<.5)
                {
                    half4 tex=tex2D(_BloomWeather,uv*.047);
                    half clusters=smoothstep(.56,.81,tex.g*.58+tex.r*.42);
                    half speck=smoothstep(.55,.95,tex.b);
                    half distant=smoothstep(5,19,length(uv));
                    c.rgb*=.58+tex.a*.84;
                    c.rgb+=i.uv.w*distant*(clusters*.46+speck*.8)*half3(.61,.11,.065)*MW_FADE;
                }
                else if(k>7.5)
                {
                    float2 mark=float2((abs(uv.x)-.34)*1.64,uv.y-.84*abs(uv.x)+.32);
                    c.a*=saturate((1-dot(mark,mark))*4);
                    c.rgb*=.91+.39*uv.y+.38*abs(uv.x)-.32*exp2(-19*abs(uv.x));
                    c.rgb+=half3(.29,.151,.085)*smoothstep(.42,.82,uv.y);
                }
                else if(k>6.5)
                {
                    half awn=cos(uv.y*58-abs(uv.x)*6);
                    half tip=1.1*sqrt(saturate(uv.y*(1-uv.y)))+.10*awn;
                    c.a*=saturate(5*(tip-abs(uv.x)))*(.76+.24*awn);
                }
                else if (k>4.5)
                {
                    float d=dot(uv,uv);
                    if (k<5.5)
                    {
                        half seedValue=mwHash(floor(uv*12));
                        half ring=smoothstep(.16,.38,d)*(1-smoothstep(.52,.9,d));
                        c.rgb*=.071+ring*(.72+seedValue*.72)+seedValue*.23;
                        d-=.148*seedValue;
                    }
                    c.a*=saturate((1-d)/max(.055,fwidth(d))+.4);
                }
                else if(k>3.5)
                {
                    float rib=uv.x*(1.4-.4*uv.y);
                    half silk=cos(rib*31+sin(rib*9)*1.5);
                    c.rgb*=.937+.08*silk+.14*abs(uv.x);
                    c.rgb+=half3(.30,.152,.079)*smoothstep(.86,1,uv.y)*(.65+.35*silk);
                }
                else
                {
                    c.rgb*=.78+.26*abs(uv.x)+.17*saturate(1-abs(uv.x)*7);
                }
                clip(c.a-.07);
                return c;
            }
            ENDCG
        }
    }
}
