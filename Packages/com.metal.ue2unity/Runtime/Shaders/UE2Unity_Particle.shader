// UE2Unity - Particle
// Shader for particles converted from Cascade (ParticleImporter). Colour = texture x particle colour x Color x
// Intensity. "Lit" lights it like the scene (sun without shadows + ambient, both faces), unlit is self-lit glow
// (flames, fireflies, runes). Blend: alpha, additive or cutout (UE masked). Soft edge where it meets geometry.
// Wing flap (butterflies, crows): the vertices far from the middle of the texture (|u - 0.5|) rotate around the
// body; needs the vertex streams Position, Normal, Color, UV, Center, StableRandom.x (the importer sets them).
Shader "UE2Unity/Particle"
{
    Properties
    {
        _BaseMap ("Texture", 2D) = "white" {}
        [HDR] _BaseColor ("Color", Color) = (1,1,1,1)
        _Intensity ("Intensity (multiplies the colour)", Range(0, 50)) = 1
        [Toggle] _AlphaFromRed ("Opacity from the red channel (textures without alpha)", Float) = 0
        _Lit ("Lit by the scene (0 = glow, 1 = lit)", Range(0, 1)) = 0
        [Enum(Alpha,0,Additive,1,Cutout,2)] _BlendMode ("Blend", Float) = 0
        _Cutoff ("Cutout threshold", Range(0, 1)) = 0.33
        _SoftDistance ("Soft edge on geometry (m, 0 = off)", Float) = 0.3
        _Flap ("Wing flap angle (degrees, 0 = off)", Range(0, 89)) = 0
        _FlapSpeed ("Wing beats per second", Float) = 4
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 0
        [HideInInspector] _SrcBlend ("", Float) = 5
        [HideInInspector] _DstBlend ("", Float) = 10
        [HideInInspector] _ZWrite ("", Float) = 0
    }

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" "RenderPipeline"="UniversalPipeline" "IgnoreProjector"="True" "PreviewType"="Plane" }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half4 _BaseColor;
                half _Intensity, _AlphaFromRed, _Lit, _BlendMode, _Cutoff;
                float _SoftDistance, _Flap, _FlapSpeed;
            CBUFFER_END
            TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);

            struct A
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                half4 color : COLOR;
                float4 uv : TEXCOORD0;     // xy uv, zw center.xy
                float4 extra : TEXCOORD1;  // x center.z, y stable random
            };
            struct V
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                half4 color : TEXCOORD1;
                float3 normalWS : TEXCOORD2;
                float4 screenPos : TEXCOORD3;
                float fogFactor : TEXCOORD4;
            };

            V vert(A v)
            {
                V o;
                float3 pos = v.positionOS.xyz;
                float3 n = normalize(v.normalOS);
                if (_Flap > 0)
                {
                    // Rotate each half of the wing around the body line: the part along the wing shrinks by cos,
                    // the rest rises along the normal by sin. Phase per particle from its stable random.
                    float3 center = float3(v.uv.zw, v.extra.x);
                    float wing = saturate(abs(v.uv.x - 0.5) * 2);
                    float a = radians(_Flap) * wing * sin((_Time.y * _FlapSpeed + v.extra.y * 7.0) * 6.2831853);
                    float3 d = pos - center;
                    float3 lateral = d - n * dot(d, n);
                    float r = length(lateral);
                    pos += n * (r * sin(a)) - lateral * (1 - cos(a));
                }
                VertexPositionInputs p = GetVertexPositionInputs(pos);
                o.positionCS = p.positionCS;
                o.uv = TRANSFORM_TEX(v.uv.xy, _BaseMap);
                o.color = v.color;
                o.normalWS = TransformObjectToWorldNormal(n);
                o.screenPos = ComputeScreenPos(p.positionCS);
                o.fogFactor = ComputeFogFactor(p.positionCS.z);
                return o;
            }

            half4 frag(V i, bool front : SV_IsFrontFace) : SV_Target
            {
                half4 t = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv);
                if (_AlphaFromRed > 0.5) t.a = t.r;
                half4 c = t * i.color * _BaseColor;
                c.rgb *= _Intensity;
                if (_BlendMode > 1.5) clip(c.a - _Cutoff);

                if (_Lit > 0)
                {
                    float3 n = normalize(i.normalWS) * (front ? 1 : -1);
                    Light sun = GetMainLight();
                    half3 light = sun.color * saturate(abs(dot(n, sun.direction))) + SampleSH(n);
                    c.rgb = lerp(c.rgb, c.rgb * light, _Lit);
                }

                if (_SoftDistance > 0 && _BlendMode < 1.5)
                {
                    float2 suv = i.screenPos.xy / i.screenPos.w;
                    float scene = LinearEyeDepth(SampleSceneDepth(suv), _ZBufferParams);
                    float self = i.screenPos.w;
                    c.a *= saturate((scene - self) / _SoftDistance);
                }

                if (_BlendMode > 0.5 && _BlendMode < 1.5)
                {
                    c.rgb *= c.a;   // additive: One One
                    c.rgb = MixFogColor(c.rgb, half3(0, 0, 0), i.fogFactor);
                }
                else
                    c.rgb = MixFog(c.rgb, i.fogFactor);
                if (_BlendMode > 1.5) c.a = 1;
                return c;
            }
            ENDHLSL
        }
    }
}
