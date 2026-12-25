// Faceted pickup crystal. URP Lit stayed matte in dark space, so this draws a tight
// main-light highlight, a fresnel rim, and a little inner glow on the shared gem tint.
Shader "TitanOrbit/GemCrystal"
{
    Properties
    {
        [MainColor] _BaseColor ("Color", Color) = (0.87, 0.67, 1, 0.55)
        _Color ("Color", Color) = (0.87, 0.67, 1, 0.55)
        _SpecularPower ("Specular Power", Range(8, 256)) = 140
        _SpecularStrength ("Specular Strength", Range(0, 8)) = 3.2
        _FresnelPower ("Fresnel Power", Range(0.5, 8)) = 2.2
        _FresnelStrength ("Fresnel Strength", Range(0, 3)) = 1.15
        _InnerGlow ("Inner Glow", Range(0, 1)) = 0.22
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "GemCrystal"
            Tags { "LightMode" = "UniversalForward" }

            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Back

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _BaseColor;
                half4 _Color;
                half _SpecularPower;
                half _SpecularStrength;
                half _FresnelPower;
                half _FresnelStrength;
                half _InnerGlow;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float fogFactor : TEXCOORD2;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                VertexPositionInputs pos = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs nrm = GetVertexNormalInputs(input.normalOS);
                output.positionCS = pos.positionCS;
                output.positionWS = pos.positionWS;
                output.normalWS = nrm.normalWS;
                output.fogFactor = ComputeFogFactor(pos.positionCS.z);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half4 tint = _BaseColor.a > 0.001 ? _BaseColor : _Color;
                half3 albedo = tint.rgb;
                half3 normalWS = normalize(input.normalWS);
                half3 viewWS = normalize(GetWorldSpaceViewDir(input.positionWS));

                Light mainLight = GetMainLight();
                half ndotl = saturate(dot(normalWS, mainLight.direction));
                half wrap = ndotl * 0.62 + 0.38;
                half3 ambient = SampleSH(normalWS) * 0.45 + 0.16;
                half3 diffuse = albedo * (ambient + wrap * mainLight.color);

                half3 halfWS = normalize(mainLight.direction + viewWS);
                half ndoth = saturate(dot(normalWS, halfWS));
                half spec = pow(ndoth, _SpecularPower) * _SpecularStrength;
                half sparkle = pow(ndoth, _SpecularPower * 2.0) * (_SpecularStrength * 0.85);
                half3 highlight = (spec + sparkle) * mainLight.color;

                half fresnel = pow(1.0 - saturate(dot(normalWS, viewWS)), _FresnelPower) * _FresnelStrength;
                half3 rim = lerp(albedo, half3(1, 1, 1), 0.55) * fresnel;

                half3 rgb = diffuse + highlight + rim + albedo * _InnerGlow;
                rgb = MixFog(rgb, input.fogFactor);
                return half4(rgb, tint.a);
            }
            ENDHLSL
        }
    }

    FallBack Off
}
