Shader "Hidden/ABPlayer/PassthroughCameraGaussianBlur"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _BlurSigma ("Blur Sigma", Float) = 4.0
        _EdgeExtensionScale ("Edge extension", Float) = 3.3
        _EdgeSampleRadius ("Edge Sample Radius", Range(0, 1)) = 0.06
        _CaptureEdgeFeatherPixels ("Capture Edge Feather Pixels", Float) = 16.0
        _CornerRadiusPixels ("Corner Radius Pixels", Float) = 0.0
        _SourceRect ("Source Sub-Rect", Vector) = (0, 0, 1, 1)
        _UseSourceTone ("Use Source Tone", Float) = 0.0
        _SourceToneGain ("Source Tone Gain", Vector) = (1, 1, 1, 1)
        _SourceToneOffset ("Source Tone Offset", Vector) = (0, 0, 0, 0)
        _SourceSaturation ("Source Saturation", Float) = 1.0
        _WrapHorizontal ("Wrap Horizontal", Float) = 0.0
        [HideInInspector] _PicoTapGrid ("PICO taps and UV step", Vector) = (0, 0, 0, 0)
        [HideInInspector] _PicoSourceGamma ("PICO encoded video", Float) = 0
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        CGINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex, _EdgeColorTex;
        float4 _MainTex_TexelSize;
        float4 _SourceRect, _SourceToneGain, _SourceToneOffset;
        float4 _PicoTapGrid;
        float _PicoSourceGamma;
        float _BlurSigma, _EdgeSampleRadius, _EdgeExtensionScale, _DownsampleFactor;
        float _CaptureEdgeFeatherPixels, _CornerRadiusPixels, _UseSourceTone, _WrapHorizontal, _SourceSaturation;
        half4 sampleAt(float2 uv)
        {
            float u = _WrapHorizontal > 0.5 ? (uv.x - floor(uv.x)) : saturate(uv.x);
            return tex2D(_MainTex, float2(u, saturate(uv.y)));
        }
        half4 gaussian(float2 uv, float2 axis)
        {
            float sigma = max(0.5, _BlurSigma);
            float invTwoSigmaSq = -0.5 / (sigma * sigma);
            int radius = clamp((int)ceil(sigma * 2.75), 1, 24);
            half4 sum = sampleAt(uv);
            float weight = 1.0;
            [loop] for (int k = 1; k <= radius; k += 2)
            {
                float d1 = (float)k;
                float w1 = exp(d1 * d1 * invTwoSigmaSq);
                if (k + 1 <= radius)
                {
                    float d2 = (float)(k + 1);
                    float w2 = exp(d2 * d2 * invTwoSigmaSq);
                    float wPair = w1 + w2;
                    float offset = (d1 * w1 + d2 * w2) / max(wPair, 1e-6);
                    sum += (sampleAt(uv + axis * offset) + sampleAt(uv - axis * offset)) * wPair;
                    weight += 2.0 * wPair;
                }
                else
                {
                    sum += (sampleAt(uv + axis * d1) + sampleAt(uv - axis * d1)) * w1;
                    weight += 2.0 * w1;
                }
            }
            return sum / weight;
        }
        half4 down(v2f_img i):SV_Target
        {
            int n=clamp((int)_DownsampleFactor,2,8); half4 sum=0;
            float4 rect = (_SourceRect.z > 0.001 && _SourceRect.w > 0.001) ? _SourceRect : float4(0, 0, 1, 1);
            float2 texel = abs(_MainTex_TexelSize.xy);
            float2 minUv = rect.xy + 0.5 * texel;
            float2 maxUv = max(minUv, rect.xy + rect.zw - 0.5 * texel);
            float2 centerUv = rect.xy + i.uv * rect.zw;
            int2 taps = int2(n, n);
            float2 stride = _MainTex_TexelSize.xy;
            if (_PicoTapGrid.x > 0.5)
            {
                taps = int2(_PicoTapGrid.xy);
                stride = _PicoTapGrid.zw;
            }
            [loop] for(int y=0;y<taps.y;y++) [loop] for(int x=0;x<taps.x;x++)
            {
                float2 tapUv = centerUv + (float2(x,y)-.5*(float2(taps)-1)) * stride;
                tapUv.x = _WrapHorizontal > 0.5 && rect.z >= 0.999
                    ? (tapUv.x - floor(tapUv.x))
                    : clamp(tapUv.x, minUv.x, maxUv.x);
                tapUv.y = clamp(tapUv.y, minUv.y, maxUv.y);
                sum += tex2D(_MainTex, tapUv);
            }
            half4 col = sum/(taps.x*taps.y);
            if (_PicoSourceGamma > 0.5)
                col.rgb = GammaToLinearSpace(col.rgb);
            if (_UseSourceTone > 0.5)
            {
                if (abs(_SourceSaturation - 1.0) > 0.001)
                {
                    half y = dot(col.rgb, half3(0.2126, 0.7152, 0.0722));
                    col.rgb = saturate(lerp(y.xxx, col.rgb, (half)_SourceSaturation));
                }
                col.rgb = saturate(col.rgb * _SourceToneGain.rgb + _SourceToneOffset.rgb);
            }
            return col;
        }
        half4 horizontal(v2f_img i):SV_Target { return gaussian(i.uv,float2(_MainTex_TexelSize.x,0)); }
        half4 vertical(v2f_img i):SV_Target { return gaussian(i.uv,float2(0,_MainTex_TexelSize.y)); }
        half4 edge(v2f_img i):SV_Target
        {
            // The palette traverses the left, top, right and bottom sides of the capture.
            float t = i.uv.x * 4;
            float a = lerp(.06, .94, frac(t));
            float2 center = t < 1 ? float2(.06, a) : t < 2 ? float2(a, .94) :
                t < 3 ? float2(.94, 1-a) : float2(1-a, .06);
            float4 sum = 0;
            [unroll] for (int ring = 0; ring < 4; ++ring)
            {
                float radius = (ring+1) * .25 * _EdgeSampleRadius;
                [unroll] for (int j = 0; j < 8; ++j)
                {
                    float angle = j * UNITY_PI / 4 + UNITY_PI / 7;
                    sum += sampleAt(center + radius * float2(cos(angle), sin(angle))) * ((6-ring) / 144.0);
                }
            }
            return sum;
        }
        half4 smoothEdge(v2f_img i):SV_Target
        {
            const float weights[5] = { 2.46, .34, .13, .06, .02 };
            float4 sum = tex2D(_MainTex, i.uv) * weights[0];
            [unroll] for (int k = 1; k <= 4; ++k)
            {
                float2 stepUV = float2(k / 64.0, 0);
                sum += (tex2D(_MainTex, i.uv - stepUV) + tex2D(_MainTex, i.uv + stepUV)) * weights[k];
            }
            return sum / 3.56;
        }
        half4 pad(v2f_img i):SV_Target
        {
            float2 uv = (i.uv - .5) * max(1, _EdgeExtensionScale) + .5;
            float2 clamped = saturate(uv);
            float side = uv.x < .5 ? clamped.y * .25 : .5 + (1-clamped.y) * .25;
            float cap = uv.y < .5 ? .75 + (1-clamped.x) * .25 : .25 + clamped.x * .25;
            float2 nearEdge = min(abs(uv), abs(1-uv));
            float2 outside = max(max(-uv, uv-1), 0);
            float sideWeight = outside.x > 0 ? 1 : outside.y > 0 ? 0 : step(nearEdge.x, nearEdge.y);
            float2 halfSize = .5 / max(abs(_MainTex_TexelSize.xy), .000001);
            float radius = clamp(_CornerRadiusPixels, 0, min(halfSize.x, halfSize.y));
            float2 q = abs((uv-.5) * 2 * halfSize) - (halfSize - radius);
            float2 positive = max(q, 0);
            if (all(positive > 0)) sideWeight = smoothstep(0, 1, positive.x / (positive.x + positive.y));
            if (all(outside > 0)) sideWeight = smoothstep(0, 1, outside.x / (outside.x + outside.y));
            half4 border = lerp(tex2D(_EdgeColorTex, float2(cap,.5)), tex2D(_EdgeColorTex, float2(side,.5)), sideWeight);
            float outer = length(positive) - radius;
            float delta = q.x - q.y;
            float inner = abs(delta) < radius ? .5 * (q.x + q.y - sqrt(max(0, 2*radius*radius-delta*delta))) :
                -min(abs(q.x-radius), abs(q.y-radius));
            float feather = smoothstep(-max(.001, _CaptureEdgeFeatherPixels), 0, outer > 0 ? outer : inner);
            return lerp(sampleAt(clamped), border, feather);
        }
        ENDCG
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment down
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment horizontal
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment vertical
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment pad
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment edge
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment smoothEdge
            ENDCG
        }
    }
}
