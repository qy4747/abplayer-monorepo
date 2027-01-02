#ifndef ABP_ROOM_LIGHT_INCLUDED
#define ABP_ROOM_LIGHT_INCLUDED
#include "PicoFeather.cginc"
float3 _ABPOrigin, _ABPRight, _ABPUp, _ABPAway;
float _ABPScale;

float3 panelLocal(float3 d)
{
    return float3(dot(d,_ABPRight),dot(d,_ABPUp),dot(d,_ABPAway));
}

// The compositor owns the entire passthrough image.
float4 picoProject(float3 positionWS)
{
    float3 direction = normalize(positionWS-_WorldSpaceCameraPos);
    float3 origin = panelLocal(_WorldSpaceCameraPos-_ABPOrigin);
    float3 ray = panelLocal(direction);
    float d = max(1.0,2.0*_ABPPanel.y);
    float2 w = 0;
    float3 edge = 0;
    if (ray.z > .0001 && origin.z < 0) {
        float2 p = (origin.xy-ray.xy*(origin.z/ray.z)) * _ABPScale;
        w = picoWeights(p,d,edge);
    }
    float v = _ABPTransport.w > .5 ? 0 : w.x*_ABPStyle.w;
    float g = w.y*_ABPStyle.w;
    bool mesh = _ABPTransport.z > .5;
    if (v >= .99999 && g < .00001)
        return mesh ? float4(0,0,0,1) : 0;
    float roomShare = (1.0-g)*(1.0-v);
    float3 added = edge*g;
    float mask = g + (1.0-_ABPTransport.x)*roomShare;
    // Straight RGB with reserved alpha. The external layer supplies V /
    // (V+(1-V)*T). A Unity mesh writes RGB over the same backdrop and
    // preserves its precomputed final coverage (see picoMeshAlpha).
    float alpha = mask + (mesh ? (1.0-g)*v : 0);
    return float4(added/max(.0001,mask),saturate(alpha));
}
#endif
