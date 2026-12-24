Shader "Hidden/ABPlayer/OnDeviceDepthPost"
{
    Properties
    {
        _MainTex ("Raw Depth", 2D) = "gray" {}
        _RgbTex ("Synced RGB", 2D) = "black" {}
        _PrevDepthTex ("Previous EMA Depth", 2D) = "gray" {}
        _PrevRgbTex ("Previous Synced RGB", 2D) = "black" {}
        _Convergence ("Convergence", Float) = 0.50
        _FgDilation ("Foreground Dilation", Float) = 0.45
        _InvTwoSigma2 ("Inverse 2*Sigma^2", Float) = 0.05555556
        _BorderTaperX ("Border Taper X", Float) = 0.04
        _BorderTaperY ("Border Taper Y", Float) = 0.0
        _ResetTemporal ("Reset Temporal", Float) = 0
        _FilterEnabled ("Depth Filter Enabled", Float) = 1
        _SmoothEnabled ("Smoothing Enabled", Float) = 1
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0: Mild 3x3 foreground dilation (mirrors NativeDepthPipeline.java V14 DILATE_FS).
        Pass
        {
            Name "Dilate"
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _FgDilation;

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float2 texel = _MainTex_TexelSize.xy;
                float d = saturate(tex2D(_MainTex, uv).r);
                if (_FgDilation <= 0.0001)
                    return float4(d, d, d, 1.0);
                float maxD = d;
                [unroll]
                for (int dy = -1; dy <= 1; dy++)
                {
                    [unroll]
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        float2 p = saturate(uv + float2(dx, dy) * texel);
                        maxD = max(maxD, saturate(tex2D(_MainTex, p).r));
                    }
                }
                float dOut = saturate(d + _FgDilation * (maxD - d));
                return float4(dOut, dOut, dOut, 1.0);
            }
            ENDCG
        }

        // Pass 1: Zhang & Tam separable asymmetric Gaussian X (mirrors NativeDepthPipeline.java V14 BLUR_X_FS).
        Pass
        {
            Name "BlurX"
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _InvTwoSigma2;
            float _SmoothEnabled;

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                if (_SmoothEnabled < 0.5)
                {
                    float d0 = saturate(tex2D(_MainTex, uv).r);
                    return float4(d0, d0, d0, 1.0);
                }
                float texelX = _MainTex_TexelSize.x;
                float sum = 0.0;
                float wsum = 0.0;
                [unroll]
                for (int idx = -7; idx <= 7; idx++)
                {
                    float fi = (float)idx;
                    float w = exp(-(fi * fi) * _InvTwoSigma2);
                    float2 p = saturate(uv + float2(fi * texelX, 0.0));
                    sum += tex2D(_MainTex, p).r * w;
                    wsum += w;
                }
                float dOut = saturate(sum / max(wsum, 1e-6));
                return float4(dOut, dOut, dOut, 1.0);
            }
            ENDCG
        }

        // Pass 2: Zhang & Tam separable asymmetric Gaussian Y + border taper (mirrors NativeDepthPipeline.java V14 BLUR_Y_FS).
        Pass
        {
            Name "BlurYAndTaper"
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _InvTwoSigma2;
            float _Convergence;
            float _BorderTaperX;
            float _BorderTaperY;
            float _SmoothEnabled;

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float d;
                if (_SmoothEnabled < 0.5)
                {
                    d = saturate(tex2D(_MainTex, uv).r);
                }
                else
                {
                    float texelY = _MainTex_TexelSize.y;
                    float sum = 0.0;
                    float wsum = 0.0;
                    [unroll]
                    for (int idx = -11; idx <= 11; idx++)
                    {
                        float fi = (float)idx;
                        float w = exp(-(fi * fi) * _InvTwoSigma2);
                        float2 p = saturate(uv + float2(0.0, fi * texelY));
                        sum += tex2D(_MainTex, p).r * w;
                        wsum += w;
                    }
                    d = saturate(sum / max(wsum, 1e-6));
                }
                float edgeX = min(uv.x, 1.0 - uv.x);
                float edgeY = min(uv.y, 1.0 - uv.y);
                float wx = _BorderTaperX > 0.0001 ? smoothstep(0.012, 0.012 + _BorderTaperX, edgeX) : 1.0;
                float wy = _BorderTaperY > 0.0001 ? smoothstep(0.015, 0.015 + _BorderTaperY, edgeY) : 1.0;
                d = saturate(lerp(_Convergence, d, wx * wy));
                return float4(d, d, d, 1.0);
            }
            ENDCG
        }

        // Pass 3: Static-locking motion-gated temporal EMA (mirrors NativeDepthPipeline.java V14 EMA_FS).
        Pass
        {
            Name "TemporalEma"
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            sampler2D _PrevDepthTex;
            sampler2D _RgbTex;
            sampler2D _PrevRgbTex;
            float _ResetTemporal;
            float _FilterEnabled;

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                float dCurr = saturate(tex2D(_MainTex, uv).r);
                if (_ResetTemporal > 0.5 || _FilterEnabled < 0.5)
                    return float4(dCurr, dCurr, dCurr, 1.0);

                float dPrev = saturate(tex2D(_PrevDepthTex, uv).r);
                float2 texel = _MainTex_TexelSize.xy;
                float3 cDiff = tex2D(_RgbTex, uv).rgb - tex2D(_PrevRgbTex, uv).rgb;
                float centerDiff = sqrt(dot(cDiff, cDiff) * 0.3333333);
                float sumDiff = 0.0;
                [unroll]
                for (int dy = -1; dy <= 1; dy++)
                {
                    [unroll]
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        float2 p = saturate(uv + float2(dx, dy) * texel);
                        float3 diff = tex2D(_RgbTex, p).rgb - tex2D(_PrevRgbTex, p).rgb;
                        sumDiff += sqrt(dot(diff, diff) * 0.3333333);
                    }
                }
                float motMetric = 0.5 * centerDiff + 0.5 * (sumDiff * 0.1111111);
                float motion = smoothstep(0.025, 0.090, motMetric);
                float delta = dCurr - dPrev;
                float absDelta = abs(delta);
                float deadband = 0.020 * (1.0 - motion);
                float effDelta = sign(delta) * max(0.0, absDelta - deadband);
                float hugeDrift = smoothstep(0.30, 0.55, absDelta);
                float alpha = max(lerp(0.04, 1.00, motion), 0.18 * hugeDrift);
                float dOut = saturate(dPrev + alpha * effDelta);
                return float4(dOut, dOut, dOut, 1.0);
            }
            ENDCG
        }
    }
}
