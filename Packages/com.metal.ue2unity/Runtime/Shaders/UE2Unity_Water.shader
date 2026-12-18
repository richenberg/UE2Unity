// UE2Unity - Water
// Translation of the stylized-pack water masters (Dreamscape M_Water_Base and similar): colour goes from the
// shallow to the deep water colour with the water thickness behind the surface (scene depth), opacity rises
// from the shore to the middle to full depth, two panning wave normals in world space, and a smooth, partly
// metallic PBR surface so the sky and the sun reflect (URP lighting, reflection probes / skybox).
// Needs the URP depth texture (on in the pipeline asset).
Shader "UE2Unity/Water"
{
    Properties
    {
        _ShallowColor ("Shallow colour", Color) = (0, 0.43, 0.46, 1)
        _DeepColor ("Deep colour", Color) = (0, 0.29, 0.38, 1)
        _DeepDistance ("Thickness where the deep colour is reached (m)", Float) = 4
        _OpacityShore ("Opacity at the shore", Range(0,1)) = 0.05
        _OpacityMid ("Opacity in the middle", Range(0,1)) = 0.7
        _OpacityDeep ("Opacity in deep water", Range(0,1)) = 1
        _ShoreDistance ("Thickness of the shore band (m)", Float) = 0.2
        [Normal] _WaveMap1 ("Large waves (normal)", 2D) = "bump" {}
        _WaveScale1 ("Large waves size (m per tile)", Float) = 4
        _WaveSpeed1 ("Large waves speed (tiles/s)", Float) = 0.013
        [Normal] _WaveMap2 ("Small waves (normal)", 2D) = "bump" {}
        _WaveScale2 ("Small waves size (m per tile)", Float) = 2
        _WaveSpeed2 ("Small waves speed (tiles/s)", Float) = 0.013
        _WaveStrength ("Wave strength", Range(0,2)) = 0.2
        _Metallic ("Metallic", Range(0,1)) = 0.6
        _Smoothness ("Smoothness", Range(0,1)) = 0.85
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "RenderPipeline"="UniversalPipeline" "IgnoreProjector"="True" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            // Premultiplied: the diffuse part fades with opacity, reflections stay.
            Blend One OneMinusSrcAlpha
            ZWrite Off
            Cull Back

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fog
            #define _ALPHAPREMULTIPLY_ON 1
            #define _SURFACE_TYPE_TRANSPARENT 1

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            TEXTURE2D(_WaveMap1); SAMPLER(sampler_WaveMap1);
            TEXTURE2D(_WaveMap2); SAMPLER(sampler_WaveMap2);
            CBUFFER_START(UnityPerMaterial)
                float4 _ShallowColor, _DeepColor;
                float _DeepDistance, _OpacityShore, _OpacityMid, _OpacityDeep, _ShoreDistance;
                float4 _WaveMap1_ST, _WaveMap2_ST;
                float _WaveScale1, _WaveSpeed1, _WaveScale2, _WaveSpeed2, _WaveStrength;
                float _Metallic, _Smoothness;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; float4 tangentOS : TANGENT; };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float4 screenPos : TEXCOORD2;
                float fog : TEXCOORD3;
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                VertexPositionInputs p = GetVertexPositionInputs(v.positionOS.xyz);
                o.positionCS = p.positionCS;
                o.positionWS = p.positionWS;
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                o.screenPos = ComputeScreenPos(p.positionCS);
                o.fog = ComputeFogFactor(p.positionCS.z);
                return o;
            }

            half4 frag(Varyings i) : SV_Target
            {
                float2 suv = i.screenPos.xy / i.screenPos.w;
                float sceneEye = LinearEyeDepth(SampleSceneDepth(suv), _ZBufferParams);
                float surfEye = LinearEyeDepth(i.positionCS.z, _ZBufferParams);
                float thick = max(sceneEye - surfEye, 0.0);

                float t = saturate(thick / max(_DeepDistance, 1e-3));
                half3 albedo = lerp(_ShallowColor.rgb, _DeepColor.rgb, t);
                float shore = saturate(thick / max(_ShoreDistance, 1e-3));
                half alpha = lerp(lerp(_OpacityShore, _OpacityMid, shore), _OpacityDeep, t);

                // Waves in world space (xz), panning in opposite directions.
                float2 w = i.positionWS.xz;
                float tm = _Time.y;
                half3 n1 = UnpackNormal(SAMPLE_TEXTURE2D(_WaveMap1, sampler_WaveMap1, w / max(_WaveScale1, 1e-3) + tm * _WaveSpeed1 * float2(1, 0.6)));
                half3 n2 = UnpackNormal(SAMPLE_TEXTURE2D(_WaveMap2, sampler_WaveMap2, w / max(_WaveScale2, 1e-3) - tm * _WaveSpeed2 * float2(0.7, 1)));
                half2 d = (n1.xy + n2.xy) * _WaveStrength;
                float3 up = normalize(i.normalWS);
                float3 n = normalize(up + float3(d.x, 0, d.y));

                InputData input = (InputData)0;
                input.positionWS = i.positionWS;
                input.positionCS = i.positionCS;
                input.normalWS = n;
                input.viewDirectionWS = GetWorldSpaceNormalizeViewDir(i.positionWS);
                input.shadowCoord = TransformWorldToShadowCoord(i.positionWS);
                input.fogCoord = i.fog;
                input.bakedGI = SampleSH(n);
                input.normalizedScreenSpaceUV = suv;
                input.shadowMask = half4(1, 1, 1, 1);

                SurfaceData s = (SurfaceData)0;
                s.albedo = albedo;
                s.metallic = _Metallic;
                s.smoothness = _Smoothness;
                s.occlusion = 1;
                s.alpha = alpha;
                s.normalTS = half3(0, 0, 1);

                half4 c = UniversalFragmentPBR(input, s);
                c.rgb = MixFog(c.rgb, i.fog);
                return half4(c.rgb, alpha);
            }
            ENDHLSL
        }
    }
}
