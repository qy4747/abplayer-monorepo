Shader "ABPlayer/InkFrame"
{
    Properties
    {
        _VenueLighting ("House exposure",Vector) = (0,0,0,1)
        _InkCues ("Impact, tension, cut, clock",Vector) = (0,0,0,0)
        _InkDonAdjust ("Don offset & scale",Vector) = (0,0,0,1)
        _InkGoAdjust ("Go symmetric offset & scale",Vector) = (0,0,0,1)
        _Effects ("Letterpress layer", Float) = 0
        _HideScreenHousing ("Hide fixed screen housing", Float) = 0
        _Src ("Source", Float) = 1
        _Dst ("Destination", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "DisableBatching"="True" }
        Pass
        {
            Cull Off
            Blend [_Src] [_Dst]
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            #include "../EnvironmentFilmLight.cginc"

            #define TAU 6.2831853

            float4 _InkCues;
            float4 _InkDonAdjust;
            float4 _InkGoAdjust;
            half4 _VenueLighting;
            half _Effects, _HideScreenHousing;
            struct Vertex
            {
                float4 pos : POSITION;
                float4 edges : TEXCOORD0;
                float4 pen : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Screen
            {
                float4 pos : SV_POSITION;
                float4 edges : TEXCOORD0;
                float4 pen : TEXCOORD1;
                float3 local : TEXCOORD2;
                float3 world : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Screen vert(Vertex v)
            {
                Screen o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Screen,o);
                UNITY_TRANSFER_INSTANCE_ID(v,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                float3 p = v.pos.xyz;
                float k = v.pen.x;
                o.pen = v.pen;
                o.edges = v.edges;
                if (k > 2.5)
                {
                    float alpha = k < 3.5 ? _InkCues.x : k < 4.5 ? _InkCues.y : _InkCues.z;
                    if (k < 4.5)
                    {
                        float2 pivot = v.pen.yz + float2(0,1.78);
                        float4 adj = k < 3.5 ? _InkDonAdjust : _InkGoAdjust;
                        float adjScale = adj.w > .001 ? adj.w : 1;
                        p.xy = pivot + (p.xy-pivot)*adjScale*lerp(k<3.5 ? .69 : .87,1,alpha);
                        p.x += (k < 3.5 ? adj.x : (pivot.x >= 0 ? adj.x : -adj.x));
                        p.y += adj.y;
                        p.z += adj.z;
                        if(k < 3.5) p.z += (1-alpha)*.19;
                        else p.y += .065*sin(_InkCues.w*2.9+p.x*4)-.095*(1-alpha);
                    }
                    else p.xy += (p.xy-float2(0,1.78)) * .075*(1-alpha);
                    o.pen.y = alpha;
                    if (alpha < .002) p = float3(0,0,-1);
                }
                o.local = p;
                o.world = mul(unity_ObjectToWorld,float4(p,1)).xyz;
                o.pos = UnityObjectToClipPos(float4(p,1));
                return o;
            }

            float rule(float d,float centre,float width,float pixel)
            {
                return saturate(.5+(width-abs(d-centre))/pixel)*saturate(2*width/pixel);
            }
            // A pen stroke of half width w at distance d. Strokes thinner than
            // a pixel lose brightness instead of breaking up into sparkles.
            float Pen(float d,float w,float px)
            {
                return saturate(.5+(w-d)/px)*saturate(2*w/px);
            }
            // Fans of strokes converge below pixel spacing; show their mean there.
            float Strokes(float d,float w,float spacing,float px)
            {
                return lerp(Pen(d,w,px),saturate(2*w/spacing),smoothstep(.25,.6,px/spacing));
            }
            // Arithmetic hashes: sin() loses precision on mobile GPUs at the
            // cell indices used for the large walls.
            float Hash(float n)
            {
                n = frac(n*.1031);
                n *= n+33.33;
                n *= n+n;
                return frac(n);
            }
            float Hash2(float2 p)
            {
                float3 p3 = frac(p.xyx*.1031);
                p3 += dot(p3,p3.yzx+33.33);
                return frac((p3.x+p3.y)*p3.z);
            }
            float Box(float2 p,float2 b)
            {
                float2 d = abs(p)-b;
                return length(max(d,0))+min(max(d.x,d.y),0);
            }

            // Pale dots on black whose area carries the value. Every pattern
            // settles to its mean before its cells become subpixel, so head
            // motion cannot make the tones shimmer.
            float Tone(float2 p,float cell,float cover,float px)
            {
                cover = saturate(cover);
                float2 f = frac(float2(p.x+p.y,p.x-p.y)*(.7071/cell))-.5;
                float s = px/cell;
                float dots = saturate(.5+(sqrt(cover*.3183)-length(f))/max(s,.002));
                return lerp(dots,cover,smoothstep(.2,.45,s));
            }
            float Hatch(float2 p,float2 dir,float spacing,float cover,float px)
            {
                float s = px/spacing;
                float lines = saturate(.5+(cover*.5-abs(frac(dot(p,dir)/spacing)-.5))/max(s,.002));
                return lerp(lines,saturate(cover),smoothstep(.2,.45,s));
            }
            float Sand(float2 p,float cell,float cover,float px)
            {
                float2 g = p/cell;
                float h = Hash2(floor(g));
                float2 at = frac(h*float2(7.13,3.71))*.6+.2;
                float s = px/cell;
                float dots = saturate(.5+(.17-length(frac(g)-at))/max(s,.002))*step(frac(h*13.7),saturate(cover));
                return lerp(dots,.091*saturate(cover),smoothstep(.2,.45,s));
            }
            // Distance in metres to the nearest of n jittered radial strokes.
            float Radial(float2 v,float n,float jitter,float seed,out float id,out float spacing)
            {
                float t = atan2(v.y,v.x)*(n/TAU);
                id = floor(t);
                spacing = TAU*length(v)/n;
                return abs(frac(t)-.5-(Hash(id*1.37+seed)-.5)*jitter)*spacing;
            }
            // A row of black buildings with pale contours. h is the height
            // above the panel floor; returns the silhouette coverage.
            float Skyline(float x,float h,float width,float base,float spread,float seed,float px,out float ink)
            {
                float t = x/width+seed*5;
                float cell = floor(t);
                float f = frac(t);
                float top = base+spread*Hash(cell*1.31+seed*3);
                float next = base+spread*Hash((cell+(f>.5 ? 1 : -1))*1.31+seed*3);
                float side = (.5-abs(f-.5))*width;
                ink = max(Pen(abs(h-top),.0028,px),Pen(side,.0026,px)*saturate(.5+(max(top,next)-h)/px));
                return saturate(.5+(top-h)/px);
            }
            // Approximate distance above a scalloped cloud top.
            float Cloud(float2 q,float base,float scale,float seed)
            {
                float x = q.x*scale+seed*9;
                float y = base+.17*abs(sin(x))+.07*abs(sin(x*2.3+1.7));
                float slope = scale*(.17*cos(x)*sign(sin(x))+.161*cos(x*2.3+1.7)*sign(sin(x*2.3+1.7)));
                return (q.y-y)*rsqrt(1+slope*slope);
            }

            // Panel art in panel metres: q from the panel centre, size the panel
            // extent. Each style matches the codes listed in InkFrameImporter.
            // tone is pale screentone, ink pale linework, fill black silhouettes.
            void Art(float style,float2 q,float2 size,float seed,float px,float3 cue,float boost,
                     out float tone,out float ink,out float fill)
            {
                tone = 0; ink = 0; fill = 0;
                float lo = min(size.x,size.y), hi = max(size.x,size.y);
                float2 v = q-(frac(seed*float2(3.17,7.73))-.5)*size*.22;
                float r = length(v);
                float h = q.y+.5*size.y;
                float id, spacing;
                UNITY_BRANCH if (style < .5)
                {
                    // Graded dots.
                    float a = seed*TAU;
                    float t = dot(q,float2(cos(a),sin(a)))/(.5*length(size));
                    tone = Tone(q,.034,(.03+.30*smoothstep(-.9,.9,t))*boost,px);
                }
                else UNITY_BRANCH if (style < 1.5)
                {
                    // 集中線: a clear centre ringed by tapered strokes.
                    float d = Radial(v,150,.5,seed*91,id,spacing);
                    float k = Hash(id*2.71+seed*53);
                    float start = .30*lo*(.75+.6*k)*(1-.35*cue.x);
                    float w = .0008+.0052*saturate((r-start)/(.6*hi))*(.4+Hash(id*.73+seed));
                    ink = Strokes(d,w,spacing,px)*step(.14,k)*smoothstep(start,start+.14,r);
                }
                else UNITY_BRANCH if (style < 2.5)
                {
                    // 流線: parallel strokes of mixed length, denser to one side.
                    float a = .38+.42*seed;
                    float2 dir = float2(cos(a),sin(a));
                    float t = dot(q,float2(-dir.y,dir.x))/.042;
                    float row = floor(t);
                    float k = Hash(row*1.73+seed*31), m = Hash(row*4.13+seed*17);
                    float len = .45+1.3*k;
                    float period = len+.25+1.1*m;
                    float u = frac((dot(q,dir)+m*7)/period)*period;
                    float shown = min(period-.05,len*(1+.6*cue.z));
                    float w = .0042*(.5+k)*sqrt(saturate(sin(saturate(u/shown)*3.14159)))*step(u,shown);
                    float dense = smoothstep(-1,1,t*.042/(.5*lo)+k-.5);
                    ink = Strokes(abs(frac(t)-.5-(m-.5)*.4)*.042,w,.042,px)*step(.3,m)*(.35+.65*dense);
                }
                else UNITY_BRANCH if (style < 3.5)
                {
                    // ウニフラ: fine strokes bursting from a pale core.
                    float d = Radial(v,220,.3,seed*57,id,spacing);
                    float k = Hash(id*3.11+seed*13);
                    float R = .5*lo;
                    float end = R*(.30+.80*k)*(1+.25*cue.x);
                    float begin = .05*R*(1+Hash(id*1.9+seed));
                    ink = Strokes(d,.0009+.0011*k,spacing,px)*
                        smoothstep(begin,begin+.04,r)*(1-smoothstep(end*.55,end,r));
                    tone = Tone(q,.028,.30*exp(-r/(.42*R))*boost,px);
                }
                else UNITY_BRANCH if (style < 4.5)
                {
                    // ベタフラ: wedges from the frame whose tips ring a dark centre.
                    float d = Radial(v,150,0,seed*29,id,spacing);
                    float k = Hash(id*2.37+seed*7);
                    float tip = .5*lo*(.42+.38*k*k)*(1-.3*cue.y);
                    float rim = .5*length(size);
                    float w = .30*spacing*pow(saturate((r-tip)/max(.1,.85*rim-tip)),.8);
                    ink = .30*Strokes(d,w,spacing,px)*step(tip,r);
                }
                else UNITY_BRANCH if (style < 5.5)
                {
                    // Utility pole, wires and rooftops in black against dusk dots.
                    float horizon = .26*size.y;
                    tone = Tone(q,.030,(.05+.34*exp(-max(0,h-horizon)/(.30*size.y)))*boost,px);
                    fill = Skyline(q.x,h,.50,horizon*.45,horizon*.85,seed,px,ink);
                    float x = q.x-(seed-.5)*.35*size.x;
                    float top = .86*size.y;
                    float pole = Box(float2(x,h-.5*top),float2(.045,.5*top));
                    pole = min(pole,Box(float2(x,h-top+.12),float2(.42,.022)));
                    pole = min(pole,Box(float2(x,h-top+.38),float2(.30,.019)));
                    pole = min(pole,Box(float2(x-.10,h-top+.72),float2(.065,.12)));
                    float body = saturate(.5-pole/px);
                    float sag = .5-.5*cos(TAU*x/(1.3*size.x));
                    float wires = Pen(abs(h-(top-.10-.42*sag)),.0028,px);
                    wires = max(wires,Pen(abs(h-(top-.14-.50*sag)),.0026,px));
                    wires = max(wires,Pen(abs(h-(top-.36-.58*sag)),.0026,px));
                    wires = max(wires,Pen(abs(h-(top-.40-.70*sag)),.0024,px));
                    ink = max(max(ink,wires)*(1-body),Pen(abs(pole),.0027,px));
                    fill = max(fill,body);
                }
                else UNITY_BRANCH if (style < 6.5)
                {
                    // Night skyline with a few lit windows under a toned moon.
                    float horizon = .36*size.y;
                    float2 moon = float2(.22*size.x,.5*size.y-.62);
                    float dm = length(q-moon)-.30;
                    float disc = saturate(.5-dm/px);
                    tone = lerp(Tone(q,.030,(.04+.30*exp(-max(0,h-horizon)/(.25*size.y)))*boost,px),
                                .7*Tone(q,.022,.45,px),disc);
                    float roof;
                    fill = Skyline(q.x,h,.38,horizon*.45,horizon*1.1,seed,px,roof);
                    float2 g = float2(q.x/.10,h/.14);
                    float lit = step(.84,Hash2(floor(g)+seed*17));
                    float window = saturate(.5-Box((frac(g)-.5)*float2(.10,.14),float2(.022,.034))/px);
                    ink = max(max(roof,Pen(abs(dm),.0035,px)),.40*lit*window*fill);
                }
                else UNITY_BRANCH if (style < 7.5)
                {
                    // Scalloped cloud banks, hatched underneath, dots above.
                    float front = Cloud(q,-.30*size.y,2.6,seed);
                    float back = Cloud(q,.05*size.y,3.4,seed+.37);
                    float inFront = saturate(.5-front/px);
                    float inBack = saturate(.5-back/px)*(1-inFront);
                    float2 diagonal = float2(.7071,-.7071);
                    float sky = Tone(q,.032,(.04+.22*smoothstep(-.2,.5,q.y/size.y))*boost,px);
                    tone = sky*(1-inFront-inBack) +
                        Hatch(q,diagonal,.036,.32*saturate(-front/.6),px)*inFront +
                        Hatch(q,diagonal,.036,.26*saturate(-back/.5),px)*inBack;
                    ink = max(Pen(abs(front),.0032,px),Pen(abs(back),.0028,px)*(1-inFront));
                }
                else UNITY_BRANCH if (style < 8.5)
                {
                    // Cross-hatched shadow.
                    float a = seed*TAU;
                    float g = saturate(.5+.5*dot(q,float2(cos(a),sin(a)))/(.5*length(size)));
                    float c = .20*g*boost;
                    tone = max(Hatch(q,float2(.7071,.7071),.045,c,px),
                               Hatch(q,float2(.7071,-.7071),.045,saturate(2*c-.20),px));
                }
                else
                {
                    // Sand tone.
                    tone = Sand(q,.05,.45*boost,px);
                }
            }

            half4 frag(Screen i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float level = max(0,_VenueLighting.w);
                float d = min(min(i.edges.x,i.edges.y),min(i.edges.z,i.edges.w));
                float aa = max(.00025,fwidth(d));
                // Project onto the film plane from this eye, even leaning,
                // independent of a narrower picture or mesh/overlay output.
                float3 eye = mul(unity_WorldToObject,float4(_WorldSpaceCameraPos,1)).xyz;
                float2 atFilm = abs(eye.xy + (i.local.xy-eye.xy)*
                    ((4.05-eye.z)/max(.01,i.local.z-eye.z))-float2(0,1.78));
                float outside = max(atFilm.x-2.79,atFilm.y-1.60);
                if (_Effects > .5h)
                {
                    float soft = saturate(d/aa+.35);
                    clip(outside);
                    return half4((i.pen.w*level).xxx, i.pen.y*soft);
                }
                float2 xy = i.local.xy - float2(0,1.78);
                float2 page = float2(xy.x+.47*i.local.z,xy.y-.64*i.local.z);
                // The leaves meet the film behind its frame, so a leaf's own
                // border would be hidden there. Draw it a little further out.
                float screenGap = max(abs(xy.x)-2.84,abs(xy.y)-1.655);
                float gap = min(d,screenGap-.083) +
                    sin(dot(page,float2(5.3,4.1))+i.pen.z*6)*.0022 +
                    sin(dot(page,float2(17,-13)))*.0007;
                float edge = max(.0003,fwidth(gap));
                float2 size = float2(i.edges.w+i.edges.y,i.edges.x+i.edges.z);
                float2 q = float2(i.edges.w-i.edges.y,i.edges.x-i.edges.z)*.5;
                float px = max(.0004,max(fwidth(q.x),fwidth(q.y)));
                half3 spill = ABPFilmActive() ? ABPFilmSpill(i.world) : 0;
                half luma = dot(spill, half3(.2126h, .7152h, .0722h));
                half grey = .0004h;
                half3 relight = 0;
                if (i.pen.x < .5)
                {
                    // Black gutter, one brush border per panel, then the art.
                    float pressure = .78+.22*sin(dot(page,float2(1.7,2.3))+i.pen.z*9);
                    float border = rule(gap,.031,.0072*pressure,edge);
                    // Page cues stay clear of the aperture, like the letters.
                    float3 cue = _InkCues.xyz*smoothstep(.06,.3,outside);
                    // Film spill also grows the panel's own dots.
                    float boost = 1+.65*saturate(luma*1.5);
                    float tone,ink,fill;
                    Art(i.pen.y,q,size,i.pen.z,px,cue,boost,tone,ink,fill);
                    float calm = lerp(.35,1,smoothstep(.1,1.1,screenGap));
                    float art = .0045+(tone*.13*(1-fill)+ink*.27)*calm;
                    half paper = smoothstep(.040,.040+1.5*edge,gap);
                    grey = (.0006+paper*art+border*.38)*i.pen.w;
                    // Directional colour spill washes across surrounding manga leaves,
                    // halftone dots and ink borders while keeping dark scenes quiet.
                    half paperGlow = Tone(page,.024,saturate(luma*1.2)*.65,px);
                    half spillGain = (.009h + .008h * _ABPFilmImmersion) * i.pen.w;
                    relight = spill * (spillGain * (paper * (.26h + .60h * paperGlow + 2.8h * art) + 2.2h * border));
                }
                else if (i.pen.x < 1.5)
                {
                    // The main panel: one heavy frame, then a black mat to the film.
                    half frameLine = rule(d,.034,.012,aa);
                    if (_HideScreenHousing > .5h)
                    {
                        half paper = smoothstep(.040, .040 + 1.5 * aa, d);
                        float tone = Tone(page, .024, .18, px);
                        grey = .0006 + paper * (.0045 + tone * .09) + frameLine * .38;
                        relight = spill * ((.009h + .008h * _ABPFilmImmersion) * (paper * (.22h + .50h * tone) + 1.8h * frameLine));
                    }
                    else
                    {
                        grey = .0004+frameLine*.40;
                        relight = spill * ((.012h + .012h * _ABPFilmImmersion) * (.08h + 1.6h * frameLine));
                    }
                }
                grey *= level * ABPHouseLight(.14h);
                half3 col = grey.xxx + relight;
                col = col / (1.0h + .45h * col);
                return half4(col,1);
            }
            ENDCG
        }
    }
}
