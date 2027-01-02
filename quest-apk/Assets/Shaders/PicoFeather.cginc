#ifndef ABP_PICO_FEATHER
#define ABP_PICO_FEATHER
// Metres in the panel's unscaled coordinate system. The GLES surface and
// the stereo depth mask use these same distances, including overlap crop.
float4 _ABPPanel;    // half width, half height, overlap crop, corner radius
float4 _ABPStyle;    // feather, outward, relight, video visibility
float4 _ABPTransport; // uniform room transmission, reserved, mesh, reserved
float2 _ABPFocus;     // toolbar immersion, shaped brightness slider
sampler2D _ABPPerimeter;

float3 picoBorder(float2 scaled)
{
    float2 ab = abs(scaled);
    float z = sign(scaled.x)*sign(scaled.y)*min(ab.x,ab.y)/max(max(ab.x,ab.y),.0001);
    float sector = ab.y<ab.x ? (scaled.x<0?.125:.625)-.125*z : (scaled.y>0?.375:.875)+.125*z;
    return tex2Dlod(_ABPPerimeter,float4(sector,.5,0,0)).rgb;
}

// Video coverage and colour feather coverage, shared with the video mesh.
float2 picoWeights(float2 p, out float d, out float3 edge)
{
    float2 h = _ABPPanel.xy;
    h.x *= 1.0 - _ABPPanel.z;
    bool feather = _ABPStyle.x > .5;
    bool outward = _ABPStyle.y > .5;
    float r = outward ? min(.022,min(h.x,h.y)*.45) : _ABPPanel.w;
    float2 q = abs(p) - h + r;
    d = length(max(q, 0.0)) + min(max(q.x,q.y),0.0) - r;
    edge = 0;
    if (!feather) {
        float inset = .006 * h.y;
        float aa = .009 * h.y;
        float exposed = smoothstep(-inset-aa, -inset, d);
        return float2(1.0-exposed,0);
    }
    // Same inner distance as the original Java/Quest corner profile.
    if (!outward && d <= 0) {
        float delta = q.x - q.y;
        d = abs(delta) < r ? .5*(q.x+q.y-sqrt(max(0,2*r*r-delta*delta)))
                           : -min(abs(q.x-r),abs(q.y-r));
    }
    // Keep the inner transition in sync with both GLES movie masks.
    float focus = saturate(_ABPFocus.x);
    float slider = saturate(_ABPFocus.y);
    float blend = saturate(_ABPStyle.z);
    float width = outward ? .022 : lerp(.084,.20,focus)*lerp(1.0,.64,blend);
    if (d <= -width) return float2(1,0);
    float s = saturate(1.0 + d/width);
    float fill = s*s*s*(4.0-3.0*s);
    float k = lerp(outward ? 11.0 : 16.0,1.5+3.5*(1.0-slider),focus);
    float orig;
    if (outward) {
        float fEdge = lerp(.76,.82,focus);
        orig = d > 0 ? fEdge/(1.0+k*d) : 1.0-(1.0-fEdge)*s*s;
    } else {
        float A = lerp(.4,.3,focus);
        float t = -2.0*A/(k*(1.0-A));
        float x = d+t*focus*(.4+.6*slider);
        float n = k*x*(1.0-A)+2.0*A;
        orig = saturate(x > 0 ? (1.0-A)/(1.0+k*x) : (x < t ? 1.0 : 1.0-n*n/(4.0*A)));
    }
    float f0 = outward ? lerp(.32,.42,focus) : lerp(.26,.34,focus);
    float relit = 1.0-(1.0-f0)*s*s;
    // Preserve the video coverage shared with the GLES underlay. Colour
    // feather is a seam treatment only, in BOTH lighting modes. It must
    // never extend the edge of a white movie over the room.
    float span = min(.010,.016*h.y);
    if (d >= span) return float2(0,0);
    float total = lerp(orig, relit, blend);
    float weight = total*fill;
    float video = saturate(total*(1.0-fill)/max(.001,1.0-weight));
    weight *= 1.0-smoothstep(-min(.034,.46*width),span,d);
    float2 scaled = float2(p.x*(h.y+.0001)/max(_ABPPanel.x,.0001),p.y);
    edge = picoBorder(scaled);
    float t0 = d-3.0/70.0;
    float v0 = 7.0*t0+.6;
    float B = t0 > 0 ? .7/(1.0+10.0*t0) : (t0 < -3.0/35.0 ? 1.0 : 1.0-v0*v0*(5.0/6.0));
    float luma = 1.0+edge.r+edge.g+2.0*min(edge.r,edge.g);
    edge *= 1.0-(1.0-1.0/luma)*(1.0-.6*lerp(total,B,focus));
    // The compressed white border can be darker than a lit wall. Transmit
    // more of the actual surface at the seam, without adding white to a
    // dark object. Keep edge * weight unchanged and respect RGB headroom.
    // Only release coverage for the light common to all three channels.
    // min(3*minRGB, 1-maxRGB) cannot exceed .75, even for saturated white.
    float neutral = 3.0*min(edge.r,min(edge.g,edge.b));
    float headroom = saturate(1.0-max(edge.r,max(edge.g,edge.b)));
    float clear = min(neutral,headroom)*(1.0-video)*(1.0-video);
    weight *= 1.0-clear;
    edge /= 1.0-clear;
    return float2(video,weight);
}

float picoMeshAlpha(float2 uv)
{
    float d;
    float3 edge;
    float2 w = picoWeights((uv-.5)*2.0*_ABPPanel.xy, d, edge).xy;
    float glow = w.y * _ABPStyle.w;
    float video = w.x * _ABPStyle.w;
    if (_ABPTransport.w > .5) return video;
    float alpha = 1.0 - (1.0-glow)*(1.0-video)*_ABPTransport.x;
    return (1.0-glow)*video / max(alpha,.0001);
}
#endif
