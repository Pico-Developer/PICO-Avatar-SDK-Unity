Shader "PAV/URP/PavColorTemperature"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }
    SubShader
    {
        // No culling or depth
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            HLSLPROGRAM

            #pragma vertex vert
            #pragma fragment frag

#if UNITY_VERSION >= 600000
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

            Varyings vert(Attributes input)
            {
                return Vert(input);
            }
#else
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float2 texcoord : TEXCOORD0;
                float4 vertex : SV_POSITION;
            };

            Varyings vert(appdata v)
            {
                Varyings o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.texcoord = v.uv;
#ifdef UNITY_UV_STARTS_AT_TOP
                o.texcoord.y = 1.0 - o.texcoord.y;
#endif
                return o;
            }

            sampler2D _MainTex;
#endif

#if UNITY_VERSION >= 600000
            half4 frag(Varyings i) : SV_Target
#else
            fixed4 frag(Varyings i) : SV_Target
#endif
            {
#if UNITY_VERSION >= 600000
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                half4 col = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_LinearClamp, i.texcoord, 0);
#else
                fixed4 col = tex2D(_MainTex, i.texcoord);
#endif
                //
                float3x3 colorConvert = float3x3(
                    1.08620299728099, 0.0163238132661583, 0.000618114675098461,
                    -0.0890268759392285, 0.794161363862696, -0.00267007458512025,
                    -0.00702073839516210, 0.0267542035815233, 0.745179042910558
                );

                // float3x3 colorConvert = float3x3(
                // 1.02135321698904, 0.0733614397152257, 0.00843026851797903,
                // -0.0624349286439725, 0.762328359482322, 0.00257098249999859,
                // 0.0141160214651746, 0.0649614626121963, 0.685835024019548
                // );
                
                //colorConvert = transpose(colorConvert);
                col.rgb = mul(col.rgb, colorConvert);
                return col;
            }
            ENDHLSL
        }
    }
}
