// UE2Unity - Planet
// Translation of the stylized-pack sky planet master (Dreamscape M_Planet): unlit, translucent. Surface and cloud
// textures pan sideways; lit = saturate(dot(LightDir, N)) with the material's own light direction (not the sun);
// the rim glows (fresnel ^ EdgeStrength * Strength * EdgeColor) on the lit side; opacity = saturate(2 * lit^2), so
// the night side vanishes into the sky. _EmissiveScale turns UE emissive into Unity values (pi, see the importer).
Shader "UE2Unity/Planet"
{
    Properties
    {
        _PlanetTex ("Planet texture", 2D) = "white" {}
        _CloudTex ("Planet clouds", 2D) = "black" {}
        _PlanetColor ("Planet color", Color) = (1,1,1,1)
        _CloudColor ("Cloud color", Color) = (1,1,1,1)
        _CloudVisibility ("Cloud visibility", Float) = 1
        _PlanetSpeed ("Planet speed X (UV/s)", Float) = -0.02
        _CloudSpeed ("Cloud speed X (UV/s)", Float) = 0.002
        _EdgeColor ("Edge color", Color) = (1,1,1,1)
        _Strength ("Edge strength", Float) = 200
        _EdgeExponent ("Edge exponent", Float) = 3
        _GlowAmount ("Glow amount", Float) = 1.5
        _LightDir ("Light direction (world)", Vector) = (0,1,0,0)
        _EmissiveScale ("UE emissive to Unity", Float) = 3.14159
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "RenderPipeline"="UniversalPipeline" "IgnoreProjector"="True" }

        Pass
        {
            Name "ForwardUnlit"
            Tags { "LightMode"="UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _PlanetTex_ST, _CloudTex_ST;
                half4 _PlanetColor, _CloudColor, _EdgeColor;
                float _CloudVisibility, _PlanetSpeed, _CloudSpeed, _Strength, _EdgeExponent, _GlowAmount, _EmissiveScale;
                float4 _LightDir;
            CBUFFER_END
            TEXTURE2D(_PlanetTex); SAMPLER(sampler_PlanetTex);
            TEXTURE2D(_CloudTex); SAMPLER(sampler_CloudTex);

            struct A { float4 positionOS : POSITION; float3 normalOS : NORMAL; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct V { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; float3 normalWS : TEXCOORD1; float3 positionWS : TEXCOORD2; UNITY_VERTEX_OUTPUT_STEREO };

            V vert(A v)
            {
                V o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                VertexPositionInputs p = GetVertexPositionInputs(v.positionOS.xyz);
                o.positionCS = p.positionCS;
                o.positionWS = p.positionWS;
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                o.uv = v.uv;
                return o;
            }

            half4 frag(V i) : SV_Target
            {
                float3 n = normalize(i.normalWS);
                float3 view = normalize(GetWorldSpaceViewDir(i.positionWS));
                half3 surface = SAMPLE_TEXTURE2D(_PlanetTex, sampler_PlanetTex, i.uv + float2(_PlanetSpeed * _Time.y, 0)).rgb * _PlanetColor.rgb;
                half3 clouds = SAMPLE_TEXTURE2D(_CloudTex, sampler_CloudTex, i.uv + float2(_CloudSpeed * _Time.y, 0)).rgb * _CloudColor.rgb * _CloudVisibility;
                float lit = saturate(dot(_LightDir.xyz, n));
                float fres = pow(1 - saturate(dot(n, view)), _EdgeExponent) * 0.96 + 0.04;
                half3 edge = _EdgeColor.rgb * _Strength * pow(fres, _EdgeExponent);
                half3 col = (clouds + surface) * (edge * lit + lit) * _GlowAmount;
                float alpha = saturate(2 * lit * lit);
                return half4(col * alpha * _EmissiveScale, alpha);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
