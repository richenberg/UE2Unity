// UE2Unity - TintMask
// URP PBR shader for UE "tint mask" master materials (e.g. Polyphoria M_Base_Complex_Master):
// an ID map selects regions (R, G, B, A and the two-channel overlaps Y=R+G, M=R+B, C=G+B)
// and each region multiplies the albedo by its color. Tint alpha = blend strength.
// Colors are editable per material, so variants don't need baked textures.
Shader "UE2Unity/TintMask"
{
    Properties
    {
        _BaseMap ("Albedo", 2D) = "white" {}
        _BaseColor ("Color", Color) = (1,1,1,1)
        _TintMask ("Tint Mask (ID)", 2D) = "black" {}
        _TintR ("Tint R (A = blend)", Color) = (1,1,1,0)
        _TintG ("Tint G (A = blend)", Color) = (1,1,1,0)
        _TintB ("Tint B (A = blend)", Color) = (1,1,1,0)
        _TintA ("Tint A (A = blend)", Color) = (1,1,1,0)
        _TintY ("Tint Y = R+G (A = blend)", Color) = (1,1,1,0)
        _TintM ("Tint M = R+B (A = blend)", Color) = (1,1,1,0)
        _TintC ("Tint C = G+B (A = blend)", Color) = (1,1,1,0)
        [Toggle] _UseOverlaps ("Use Y/M/C overlap regions", Float) = 1
        [Toggle] _UseAlphaChannel ("Use mask alpha region", Float) = 1
        [Normal] _BumpMap ("Normal", 2D) = "bump" {}
        _BumpScale ("Normal Scale", Float) = 1
        _MetallicGlossMap ("Metallic (R) Smoothness (A)", 2D) = "white" {}
        _Metallic ("Metallic", Range(0,1)) = 0
        _Smoothness ("Smoothness", Range(0,1)) = 0.5
        [Toggle] _UseMetallicMap ("Use Metallic Map", Float) = 0
        _OcclusionMap ("Occlusion (G)", 2D) = "white" {}
        _Cutoff ("Alpha Cutoff", Range(0,1)) = 0.333
        [Toggle(_ALPHATEST_ON)] _AlphaClip ("Alpha Clip", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" "Queue"="Geometry" }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            half4 _BaseColor;
            half4 _TintR, _TintG, _TintB, _TintA, _TintY, _TintM, _TintC;
            half _UseOverlaps, _UseAlphaChannel;
            half _BumpScale, _Metallic, _Smoothness, _UseMetallicMap, _Cutoff;
        CBUFFER_END
        TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fog

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            TEXTURE2D(_TintMask); SAMPLER(sampler_TintMask);
            TEXTURE2D(_BumpMap); SAMPLER(sampler_BumpMap);
            TEXTURE2D(_MetallicGlossMap); SAMPLER(sampler_MetallicGlossMap);
            TEXTURE2D(_OcclusionMap); SAMPLER(sampler_OcclusionMap);

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; float4 tangentOS : TANGENT; float2 uv : TEXCOORD0; };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float3 normalWS : TEXCOORD2;
                float4 tangentWS : TEXCOORD3;
                float fogFactor : TEXCOORD4;
            };

            Varyings vert(Attributes i)
            {
                Varyings o;
                VertexPositionInputs p = GetVertexPositionInputs(i.positionOS.xyz);
                VertexNormalInputs n = GetVertexNormalInputs(i.normalOS, i.tangentOS);
                o.positionCS = p.positionCS;
                o.positionWS = p.positionWS;
                o.normalWS = n.normalWS;
                o.tangentWS = float4(n.tangentWS, i.tangentOS.w * GetOddNegativeScale());
                o.uv = TRANSFORM_TEX(i.uv, _BaseMap);
                o.fogFactor = ComputeFogFactor(p.positionCS.z);
                return o;
            }

            half3 TintColor(half4 c) { return lerp(half3(1,1,1), c.rgb, saturate(c.a)); }

            half3 Tint(half4 m)
            {
                half wy = 0, wm = 0, wc = 0;
                if (_UseOverlaps > 0.5) { wy = min(m.r, m.g); wm = min(m.r, m.b); wc = min(m.g, m.b); }
                half wr = max(0, m.r - wy - wm), wg = max(0, m.g - wy - wc), wb = max(0, m.b - wm - wc);
                half wa = _UseAlphaChannel > 0.5 ? m.a : 0;
                half sum = wr + wg + wb + wa + wy + wm + wc;
                half3 t = TintColor(_TintR) * wr + TintColor(_TintG) * wg + TintColor(_TintB) * wb + TintColor(_TintA) * wa
                        + TintColor(_TintY) * wy + TintColor(_TintM) * wm + TintColor(_TintC) * wc;
                return sum < 1 ? t + (1 - sum) : t / sum;
            }

            half4 frag(Varyings i, bool frontFace : SV_IsFrontFace) : SV_Target
            {
                half4 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv) * _BaseColor;
                #ifdef _ALPHATEST_ON
                clip(albedo.a - _Cutoff);
                #endif
                albedo.rgb *= Tint(SAMPLE_TEXTURE2D(_TintMask, sampler_TintMask, i.uv));

                half3 nTS = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, i.uv), _BumpScale);
                float3 bitangent = i.tangentWS.w * cross(i.normalWS, i.tangentWS.xyz);
                float3 N = normalize(TransformTangentToWorld(nTS, half3x3(i.tangentWS.xyz, bitangent, i.normalWS)));
                if (!frontFace) N = -N;

                half4 ms = SAMPLE_TEXTURE2D(_MetallicGlossMap, sampler_MetallicGlossMap, i.uv);

                InputData d = (InputData)0;
                d.positionWS = i.positionWS;
                d.positionCS = i.positionCS;
                d.normalWS = N;
                d.viewDirectionWS = GetWorldSpaceNormalizeViewDir(i.positionWS);
                d.shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                d.fogCoord = i.fogFactor;
                d.bakedGI = SampleSH(N);
                d.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(i.positionCS);
                d.shadowMask = half4(1,1,1,1);

                SurfaceData s = (SurfaceData)0;
                s.albedo = albedo.rgb;
                s.metallic = _UseMetallicMap > 0.5 ? ms.r : _Metallic;
                s.smoothness = _UseMetallicMap > 0.5 ? ms.a : _Smoothness;
                s.normalTS = nTS;
                s.occlusion = SAMPLE_TEXTURE2D(_OcclusionMap, sampler_OcclusionMap, i.uv).g;
                s.alpha = 1;

                half4 c = UniversalFragmentPBR(d, s);
                c.rgb = MixFog(c.rgb, i.fogFactor);
                return c;
            }
            ENDHLSL
        }

        UsePass "Universal Render Pipeline/Lit/SHADOWCASTER"
        UsePass "Universal Render Pipeline/Lit/DEPTHONLY"
        UsePass "Universal Render Pipeline/Lit/DEPTHNORMALS"
    }
    FallBack "Universal Render Pipeline/Lit"
}
