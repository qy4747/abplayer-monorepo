Shader "Hidden/ABPlayer/MusicWorlds/BloomSky"
{
    SubShader
    {
        Tags { "Queue"="Geometry+20" "RenderType"="Opaque" }
        Pass
        {
            Cull Off ZWrite Off
            CGPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Bloom.cginc"
            struct Input { float4 vertex : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Output
            {
                float4 pos:SV_POSITION;
                float3 ray:TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Output vert(Input v)
            {
                Output o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(Output,o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos=UnityObjectToClipPos(v.vertex);
                o.ray=v.vertex.xyz;
                return o;
            }

            // Each ridge closes on itself. Projecting onto a circle avoids a seam at the back.
            half hills(float2 p, half level)
            {
                half2 n=tex2D(_BloomWeather,p).rg;
                half2 grit=tex2D(_BloomWeather,p*4.2).rg;
                return level+dot(n-.5,half2(.184,.051))+dot(grit-.5,half2(.042,.019));
            }
            half4 frag(Output i) : SV_Target
            {
                float3 d=normalize(i.ray);
                float2 dir=d.xz/max(.0001,length(d.xz));
                float h=d.y;
                float warm = .28*_BloomScore.y+.45*B_SURGE+.17*MW_CHORUS;
                float3 sun=normalize(float3(-.469,.132+.038*B_GROW,1));
                float r=length(d-sun);
                float source=exp2(-r*2.76);
                float haze=saturate(.03+source*1.05);
                half3 coral=half3(1,.42,.21);
                half3 zenith=lerp(half3(.019,.028,.105),half3(.041,.142,.27),.29+warm*.36);
                half3 band=lerp(half3(.23,.174,.305),half3(.96,.388,.17),haze);
                half3 col=lerp(band, zenith, smoothstep(.055,.54,h));
                col+=half3(.267,.12,.084)*exp2(-abs(h-.148)*13.2);
                // The high cirrus drift in stage space, never in screen coordinates.
                float2 uv=d.xz/(max(h,.034)+.14)*float2(.068,.14)+float2(MW_TIME*.00093,.12);
                half2 fold=tex2D(_BloomWeather,uv*.62).rg;
                half2 cloud=tex2D(_BloomWeather,uv+fold*.058).rg;
                half2 edges=tex2D(_BloomWeather,uv*2.63+cloud*.025).rg;
                half billow = dot(cloud,half2(.57,.15))+dot(edges,half2(.19,.09));
                half density=smoothstep(.45,.66,billow)*smoothstep(.04,.22,h);
                half3 shade=lerp(half3(.098,.065,.182),half3(.60,.208,.215),source*1.33);
                shade+=coral*(.17+.84*source)*saturate(1-(billow-.5)*6);
                col=lerp(col,shade,density*.83);
                col+=half3(.82,.46,.27)*(.32+warm*.38)*source*source;
                col+=half3(.87,.58,.29)*exp2(-r*17)*(.77+warm*.52);
                col+=half3(.95,.65,.32)*exp2(-r*38)*1.21;
                col+=half3(1,.92,.63)*smoothstep(.034,.031,r)*1.16;
                if(h<.36)
                {
                    half m=hills(dir*.67+.17,.158-.095*haze);
                    half v=hills(dir*.43+.64,.104-.084*haze);
                    half w=hills(dir*.32-.15,.056-.071*haze);
                    half3 light=bAir(haze);
                    light*=.78+.26*fold.x;
                    half fog=saturate(.5+(.062-h)*5+cloud.r*.23);
                    col=lerp(col,light*(.55+.33*fog)+half3(.11,.064,.093),smoothstep(-.002,.002,m-h));
                    col=lerp(col,light*(.26+.4*fog)+half3(.023,.017,.044),smoothstep(-.002,.002,v-h));
                    col=lerp(col,light*(.075+.32*fog)+half3(.016,.029,.045),smoothstep(-.002,.002,w-h));
                    col+=.13*light*saturate((.102-h)*15)*(.32+.78*cloud.y);
                }
                col+=coral*source*source*(.24+warm*.27);
                col+=_MW_ColorB.rgb*.036*(1-haze);
                col=lerp(col,mwTone(col),smoothstep(.27,.92,col.r)*.68);
                return half4(mwDither(col*lerp(.65,.9,B_GROW)*MW_FADE,i.pos.xy),1);
            }
            ENDCG
        }
    }
}
