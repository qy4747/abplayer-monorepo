#ifndef ABP_BLOOM_INCLUDED
#define ABP_BLOOM_INCLUDED
#include "MusicWorld.cginc"
sampler2D _BloomWeather;
float4 _BloomScore;    // populations before/after release, wave age, anticipation
float4 _BloomVerse;    // current and outgoing lines, sprouting, strength of entrance
#define B_AGE _BloomScore.z
#define B_WAIT _BloomScore.w
#define B_ACCENT _BloomVerse.w
#define B_SURGE (smoothstep(0,.36,B_AGE)*(1-smoothstep(1.8,5.8,B_AGE))*B_ACCENT)
#define B_GROW _BloomVerse.z
#define B_MR _MW_Line.w

// The flow curves from the cherry along the slope, past the listener and up the far bank.
float bDepth(float x)
{
    return 3.54+.114*min(x,0)*min(x,0)-.51*sin(.72*x+.36);
}

float bDelay(float2 p)
{
    if (B_MR>.5) return .092*length(p);
    float travel=abs(p.x+5.6)/8.5;
    return travel+.068*abs(p.y-bDepth(clamp(p.x,-5.6,8)));
}

// Band energy, melodic height, sustained level and accent at the passage of a single wave.
float4 bFlow(float delay, float band)
{
    float row=_MW_Clock.y-delay*_MW_Clock.z;
    float4 sound=tex2Dlod(_MW_Hist,float4(band,(row+.5)*_MW_Clock.w,0,0));
    return lerp(float4(0,.5,0,0),sound,saturate(row)*saturate((4.12-delay)*2));
}

float bCrest(float4 sound, float front, float delay)
{
    float stroke=smoothstep(.08,.56,sound.w);
    float4 miss=(delay-_MW_ShellAge*.82)/.18;
    float beatWave=dot(exp(-miss*miss)*_MW_ShellPower*exp(-_MW_ShellAge*1.15),1);
    float drumPush=max(beatWave*.62,MW_KICK*.32+MW_SNARE*.20);
    float surge=B_ACCENT*1.25*exp2(-front*front*17);
    return max(max(.94*stroke,drumPush),surge);
}

float bPopulation(float front)
{
    return lerp(_BloomScore.x,_BloomScore.y,smoothstep(-.11,.82,front));
}

half3 bPigment(float species)
{
    half3 poppy = lerp(half3(.81,.043,.092),half3(1.18,.23,.165),smoothstep(.18,.5,species));
    half3 petal = lerp(poppy,half3(1.22,.52,.42),smoothstep(.48,.6,species));
    petal = lerp(petal,half3(1.38,1.02,.64),smoothstep(.62,.69,species));
    return lerp(petal,half3(.98,.24,.55),smoothstep(.79,.87,species));
}

half3 bAir(float glint)
{
    return lerp(half3(.22,.265,.37),half3(1.02,.58,.34),glint);
}

float3 bHand(float3 p, float4 hand)
{
    float3 d = p-hand.xyz;
    return d*(hand.w*saturate(1-dot(d,d)*3.7));
}

// Heavy limbs follow the longer phrase. The fast accents pass through the meadow instead.
float4 bBough(float3 p)
{
    float2 offset = p.xz - float2(-5.2,6.56);
    float reach = length(offset);
    float flex = saturate((.58*reach + .58*p.y - .27)*.27);
    float phase = dot(offset,float2(.74,.47))+.54*p.y;
    float lag=abs(offset.x)*.096+.057*flex;
    float4 sound=bFlow(lag,.42);
    float wave=B_AGE-lag;
    float gust=B_ACCENT*smoothstep(-.24,.58,wave)*(1-smoothstep(.58,2.45,wave));
    float breeze=.109*sin(MW_TIME*1.09-phase*.47)+.043*sin(MW_TIME*1.76-phase*.77);
    float bend=breeze*(1-.71*B_WAIT)+.26*sound.z+.61*gust-.14*B_WAIT;
    return float4(float3(bend,.135*gust-.19*bend*sin(phase),-.34*bend)*flex,bCrest(sound,wave,lag));
}
#endif
