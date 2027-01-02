// Each ribbon faces the seat, not an individual eye. Its two ends stay fixed in 3D.
float3 StarRibbon(float3 a, float3 b, float2 uv, float start, float end)
{
    float3 across = cross(b-a,a-float3(0,1.25,0));
    across *= rsqrt(max(.000001,dot(across,across)));
    return lerp(a,b,uv.y) + across*((2*uv.x-1)*lerp(start,end,uv.y));
}

float3 StarSpark(float3 ray, float t)
{
    return ray*(1-exp(-2.25*t))-float3(0,1.31*t*t,0);
}

sampler2D _StarFlow;
half3 StarFlame(float2 uv, float seed)
{
    float h=1-uv.y, t=_StarFinale.x;
    float2 flow=float2(uv.x*.38+seed,h*.95-1.6*t+seed*2);
    half3 curl=tex2Dlod(_StarFlow,float4(flow,0,1)).rgb-.5h;
    half3 tips=tex2Dlod(_StarFlow,float4(flow*2.4+curl.xy*.23+float2(0,.7*t),0,0)).rgb-.5h;
    half x=(2*uv.x-1)/min(1,.22+1.54*h)+(curl.x+tips.y*.52)*(.18+1.22*h);
    half body=1.12-abs(x)*1.45-h*1.39+(curl.y*1.32+tips.x*.85)*(.42+h);
    half edge=saturate(12*min(uv.x,1-uv.x))*saturate(h*46)*saturate(uv.y*9);
    half core=smoothstep(.02h,.83h,body);
    return edge*smoothstep(-.22h,.14h,body)*half3(1.5,.14+.95*core,.009+.54*core*core);
}

void StarseaRig(inout float3 p, inout float2 uv, inout half3 rgb, float4 cue, float seconds, out half shape)
{
    float beat=_StarStage.y, lift=_StarStage.z, tension=_StarStage.w;
    float2 corner=float2(2*uv.x-1,1-2*uv.y);
    int kind = (int)-cue.w;
    shape=kind==8 ? cue.z : 0;
    if (kind<=2)
    {
        bool top=p.y>10;
        bool audience=top && abs(p.x)>7 && _StarSweepLeft.x>0;
        bool tier=abs(p.x)>9;
        half strength = (.55+.53*lift+.42*beat)*(top ? 1.0-.54*_StarFinale.w : .74);
        rgb = lerp(rgb,half3(.15,.38,1),.84*tension)*strength;
        if (audience)
        {
            p=(tier ? float3(15.96,13.7,15.94) : StarFloorLamp)*float3(sign(p.x),1,1);
            rgb=(tier ? StarTierLight : StarFloorLight)*StarPower();
        }
        if (kind==1)
        {
            float3 farEnd=cue.xyz;
            float width=top ? 1.63 : .69;
            if (audience)
            {
                float4 aim=StarAim(p.x);
                farEnd=tier ? StarTier(aim.zw) : float3(aim.x,.04,aim.y);
                farEnd.x*=sign(p.x);
                width=tier ? 2.48 : 1.08;
                rgb*=.72-.19*uv.y;
            }
            else if (top)
            {
                float fan=lerp(cue.x,cue.y,saturate(lift*1.2));
                fan=lerp(fan,-p.x*.92,tension);
                float drift=sin(seconds*.66+cue.z)*1.1 + lift*4.3*sin(seconds*1.45+cue.z*1.7);
                farEnd=p+float3(fan+sign(p.x)*drift,13.8,-4)*1.22;
                rgb*=1.28*(1-uv.y);
            }
            p=StarRibbon(p,farEnd,uv,top ? .114 : .085,width);
            if (audience)
            {
                // Interpolate lateral distance, not UV, across the widening cone.
                shape=-lerp(.114,width,uv.y);
                uv.x=(uv.x-.5)*shape;
                uv.y*=.67;
            }
        }
        else
        {
            // Keep the flares below the screen lip and above the header.
            float radius=cue.x*(top ? 1 : .75);
            p.xy+=corner*float2(radius,min(radius, top ? .64 : .36));
            p.z-=.025;
            rgb*=cue.y;
        }
    }
    else if (kind>=10)
    {
        // A slow drift between songs gives way to a single, faster curtain of gold.
        bool dust=cue.z<0;
        float u=dust ? frac(cue.x+seconds*(.078+.05*cue.y))
                     : saturate((_StarFinale.x-1.6-2.33*cue.x)/(1.21+.84*cue.y));
        float fade=smoothstep(0,.12,u)*(1-smoothstep(.91,1,u));
        float floorY=max(6.6,1.52+.66*(p.z+.7));
        float3 fall=float3(dust ? 2.8 : 4.1+2.6*cue.y,p.y-floorY,-.7);
        float3 a=p-fall*(dust ? u : u*(.78+.22*u));
        float size=fade*(.7+.55*cue.y);
        if (kind==10)
            p=StarRibbon(a,a+fall*(dust ? .026 : .13+.15*cue.y),uv,.039*size,0);
        else
            p=a+float3(corner.x,corner.y*.74,-corner.y*.68)*size*(dust ? .12 : .21);
        rgb*=fade*(dust ? (.42+.46*lift)*(1-.62*tension) : 2.36)*(.77+.23*sin(17*seconds+31*cue.x));
    }
    else if (kind>=8)
    {
        float t=saturate((_StarFinale.x-cue.x)/.82);
        float liftOff=smoothstep(0,.26,t);
        float fuel=liftOff*(1-smoothstep(.47,1,t));
        float3 base=p+float3(0,.91*smoothstep(.52,1,t),0);
        float height=cue.y*fuel*(1+.065*sin(36*t+cue.z));
        if (kind==8)
            p=StarRibbon(base,base+float3(sign(p.x)*height*.14,height,0),uv,1.06*fuel,1.14*fuel);
        else
        {
            p=base+float3(sign(p.x)*height*.065,height*.28,0);
            p.xy+=corner*float2(1.4,3.35)*fuel;
            rgb*=half3(1.3,.24,.016);
        }
        rgb*=fuel*1.75;
    }
    else if (kind==4)
    {
        // Side cannons launch folded foil outside the screen and the caption line.
        float seed=cue.z+_StarFinale.z*1.38;
        float age=_StarFinale.x-.45-.68*cue.x-.26*step(0,p.x);
        float t=max(0,age);
        float drag=1-exp(-2.1*t);
        float3 a=p;
        a.z-=(1.2+cue.x*3.3)*drag;
        a.x=sign(p.x)*(lerp(10.94,a.z*(.72+.48*frac(seed)),drag)+.45*sin(t*2.72+seed)*drag);
        a.y+= (8.2+9.2*cue.y)*drag-3.65*t+.23*sin(t*5+seed);
        float fade = smoothstep(0,.15,age)*smoothstep(1,3,a.y)*(1-smoothstep(4.45,5.12,t));
        float s,c;
        sincos(t*(3+cue.y*5)+seed,s,c);
        float turn=sin(t*9.6+seed);
        float2 size=float2(.038*turn,.082)*corner*fade;
        p=a+float3(c*size.x-s*size.y,s*size.x+c*size.y,.029*corner.x*c*fade);
        rgb*=fade*(.49+1.36*abs(c*turn));
        uv=float2(.5,0);
    }
    else
    {
        // Two staggered pairs followed by a gold centre shell.
        float age=_StarFinale.x-.49-(2-round(abs(p.x)/5.25))*.59-.12*step(.1,p.x);
        float t=max(0,age);
        if (kind==3 || kind==7)
        {
            float3 v=cue.xyz;
            float s,c;
            sincos(_StarFinale.z*.96,s,c);
            v.xy=float2(c*v.x-s*v.y,s*v.x+c*v.y);
            float3 a=p+StarSpark(v,t);
            float fade=smoothstep(0,.05,age)*(1-smoothstep(.63,1.55+.095*v.x,t));
            fade*=smoothstep(.09,.49,a.y-1.25-.66*a.z);
            if (kind==7)
            {
                p=a+float3(corner*.21*fade,0);
                rgb*=fade*(1.4+.59*sin(v.z*52+t*24));
            }
            else
            {
                float3 b=p+StarSpark(v,max(0,t-.29));
                p=StarRibbon(a,b,uv,.048*fade,.018*fade);
                rgb*=fade*2.9;
            }
        }
        else if (kind==5)
        {
            float flash=smoothstep(-.03,.025,age)*(1-smoothstep(.06,1.21,t));
            p.xy+=corner*flash*(1.55+5*t);
            rgb*=flash*(.23+2.7*exp(-9*t));
        }
        else
        {
            float rise=saturate(age/.46+1);
            float3 a=p-float3(0,(1-rise)*1.83,0);
            p=StarRibbon(a,a-float3(0,1.76*rise,0),uv,.042,.011);
            rgb*=2.4*rise*(1-smoothstep(0,.16,t));
        }
    }
    uv.y=1-uv.y;
}
