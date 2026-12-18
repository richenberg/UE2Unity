// UE2Unity - CloudCard
// Translation of the stylized-pack cloud card master (Dreamscape M_CloudCard): a translucent, two-sided card
// whose colour and opacity come from one gradient texture. UV = uv + UVPosition/2 + panning normal * distortion/2
// (UE lerps the offset UV and the distorted UV at 0.5). Opacity = texture * Alpha Density, softened where the
// card meets geometry (Depth Fade, in metres). Lit like UE translucency "volumetric non directional": the sun
// without N.L plus ambient, so the card reads as a volume from both sides.
Shader "UE2Unity/CloudCard"
{
    Properties
    {
        _BaseMap ("Cloud texture (RGB colour, R opacity)", 2D) = "white" {}
        _BaseColor ("Color", Color) = (1,1,1,1)
        _UVPosition ("UV Position (xy)", Vector) = (0,0,0,0)
        [Normal] _DistortMap ("Distortion normal", 2D) = "bump" {}
        _DistortTiling ("Distortion Location (tiling)", Float) = 1
        _DistortSpeed ("Distortion Speed (UV/s)", Float) = 0.01
        _DistortIntensity ("Distort Intensity", Float) = 0.1
        _AlphaDensity ("Alpha Density", Range(0,2)) = 1
        _DepthFade ("Depth Fade (m)", Float) = 10
        _SunAmount ("Sun light amount (0-1)", Range(0,1)) = 0.5
        _AmbientAmount ("Ambient light amount", Range(0,4)) = 1
        _Emission ("Self illumination", Range(0,4)) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 0
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "RenderPipeline"="UniversalPipeline" "IgnoreProjector"="True" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST, _DistortMap_ST;
                half4 _BaseColor;
                float4 _UVPosition;
                float _DistortTiling, _DistortSpeed, _DistortIntensity, _AlphaDensity, _DepthFade;
                half _SunAmount, _AmbientAmount, _Emission;
            CBUFFER_END
            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);
            TEXTURE2D(_DistortMap); SAMPLER(sampler_DistortMap);

            struct A { float4 positionOS : POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct V
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float4 screenPos : TEXCOORD2;
                float fogFactor : TEXCOORD3;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            V vert(A v)
            {
                V o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                VertexPositionInputs p = GetVertexPositionInputs(v.positionOS.xyz);
                o.positionCS = p.positionCS;
                o.positionWS = p.positionWS;
                o.uv = v.uv;
                o.screenPos = ComputeScreenPos(p.positionCS);
                o.fogFactor = ComputeFogFactor(p.positionCS.z);
                return o;
            }

            half4 frag(V i) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(i);
                float2 duv = i.uv * _DistortTiling + _DistortSpeed * _Time.y;
                float2 n = UnpackNormal(SAMPLE_TEXTURE2D(_DistortMap, sampler_DistortMap, duv)).xy;
                float2 uv = i.uv + 0.5 * _UVPosition.xy + 0.5 * n * _DistortIntensity;
                half4 t = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv);

                half alpha = saturate(t.r * _AlphaDensity);
                // Depth fade: fade out where the card is close to the opaque geometry behind it.
                float2 suv = i.screenPos.xy / i.screenPos.w;
                float sceneEye = LinearEyeDepth(SampleSceneDepth(suv), _ZBufferParams);
                float selfEye = i.screenPos.w;
                alpha *= saturate((sceneEye - selfEye) / max(_DepthFade, 1e-3));

                Light sun = GetMainLight();
                half3 light = sun.color * _SunAmount + SampleSH(half3(0, 1, 0)) * _AmbientAmount + _Emission;
                half3 col = t.rgb * _BaseColor.rgb * light;
                col = MixFog(col, i.fogFactor);
                return half4(col, alpha * _BaseColor.a);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
