// UE2Unity - SkySphere
// Skybox translation of UE's BP_Sky_Sphere material (/Engine/EngineSky/M_Sky_Panning_Clouds2):
//   t        = saturate(view.y)                        (UE: dot(CameraVector, -Z))
//   horizon  = saturate((1 - t) ^ Horizon Falloff)
//   base     = lerp(Zenith, Horizon, horizon) + sun disk
//   clouds   = noise * cloud mask (fades out 10% below the horizon) * Cloud opacity, sharpened by a second noise
//   colour   = lerp(base, Cloud colour * clouds + sun glow, saturate(clouds^2)) * Overall * 1.5
// The engine cloud textures are replaced by procedural noise (same panning speed). UE's exponential height fog
// also covers the sky sphere; it is applied here (density at the camera height, falloff per metre) because
// Unity fog does not reach the skybox. _EmissiveScale turns UE emissive into Unity values (pi, see the importer).
Shader "UE2Unity/SkySphere"
{
    Properties
    {
        [HDR] _ZenithColor ("Zenith color", Color) = (0.085, 0.154, 0.35, 1)
        [HDR] _HorizonColor ("Horizon color", Color) = (0.94, 1, 1, 1)
        [HDR] _CloudColor ("Cloud color", Color) = (0.717, 0.782, 0.885, 1)
        [HDR] _OverallColor ("Overall color", Color) = (1, 1, 1, 1)
        _HorizonFalloff ("Horizon falloff", Float) = 3
        _CloudOpacity ("Cloud opacity", Float) = 1
        _CloudSpeed ("Cloud speed", Float) = 0.1
        _CloudScale ("Cloud scale (bigger = smaller clouds)", Float) = 1.5
        _NoisePower1 ("Noise power 1", Float) = 1
        _NoisePower2 ("Noise power 2", Float) = 4
        _SunBrightness ("Sun brightness", Float) = 50
        _SunRadius ("Sun radius (1 - cos)", Float) = 0.0003
        _StarsBrightness ("Stars brightness", Float) = 0.1
        _SunHeight ("Sun height", Float) = 1
        [HDR] _SkyFogColor ("Fog over the sky: colour", Color) = (0, 0, 0, 1)
        _SkyFogDensity ("Fog over the sky: density at the camera (1/m)", Float) = 0
        _SkyFogFalloff ("Fog over the sky: height falloff (1/m)", Float) = 0.03
        _EmissiveScale ("UE emissive to Unity", Float) = 3.14159
    }

    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off

        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _ZenithColor, _HorizonColor, _CloudColor, _OverallColor, _SkyFogColor;
                float _HorizonFalloff, _CloudOpacity, _CloudSpeed, _CloudScale, _NoisePower1, _NoisePower2;
                float _SunBrightness, _SunRadius, _StarsBrightness, _SunHeight, _SkyFogDensity, _SkyFogFalloff, _EmissiveScale;
            CBUFFER_END

            struct A { float4 positionOS : POSITION; };
            struct V { float4 positionCS : SV_POSITION; float3 dir : TEXCOORD0; };

            V vert(A v)
            {
                V o;
                o.positionCS = TransformObjectToHClip(v.positionOS.xyz);
                o.dir = v.positionOS.xyz;
                return o;
            }

            float hash(float2 p) { p = frac(p * float2(123.34, 456.21)); p += dot(p, p + 45.32); return frac(p.x * p.y); }
            float noise(float2 p)
            {
                float2 i = floor(p), f = frac(p);
                float2 u = f * f * (3 - 2 * f);
                return lerp(lerp(hash(i), hash(i + float2(1, 0)), u.x), lerp(hash(i + float2(0, 1)), hash(i + float2(1, 1)), u.x), u.y);
            }
            float fbm(float2 p)
            {
                float s = 0, a = 0.5;
                for (int k = 0; k < 5; k++) { s += a * noise(p); p = p * 2.03 + 17.1; a *= 0.5; }
                return s;
            }

            half4 frag(V i) : SV_Target
            {
                float3 d = normalize(i.dir);
                float t = saturate(d.y);
                float horizon = saturate(pow(1 - t, _HorizonFalloff));

                // Stars: sparse bright points, scaled like UE (0.02 * brightness * sun height).
                float2 suv = d.xz / max(abs(d.y), 0.05) * 60;
                float stars = step(0.997, hash(floor(suv))) * 0.02 * _StarsBrightness * _SunHeight;
                float3 baseCol = lerp(_ZenithColor.rgb + stars, _HorizonColor.rgb, horizon);

                // Sun: UE sphere mask of dot(view, sun) around 1 with radius Sun Radius (disk) and 1.3 (glow).
                Light sun = GetMainLight();
                float3 sunCol = sun.color / max(max(sun.color.r, sun.color.g), max(sun.color.b, 1e-4));
                float sd = dot(d, sun.direction);
                float disk = step(1 - sd, _SunRadius);
                baseCol += disk * sunCol * _SunBrightness;

                // Clouds on a flattened dome, panning with Cloud speed like UE's panners (UV units per second).
                float2 cuv = d.xz / (d.y + 0.25) * _CloudScale;
                float pan = _Time.y * _CloudSpeed;
                float n1 = lerp(fbm(cuv + float2(0.0002, 0) * pan * 100), fbm(cuv * 1.7 + float2(0.001, 0) * pan * 100), t);
                float n2 = fbm(cuv * 0.5 + 31.7);
                float mask = (1 - saturate(-d.y / 0.1)) * _CloudOpacity;
                float c36 = pow(saturate(n1 * mask), lerp(_NoisePower1, _NoisePower2, n2));
                float c71 = c36 * c36 * 0.5 * 2;   // UE: c36 * c36 (multiply node), used as blend and glow
                float glow = saturate(pow(saturate(1 - (1 - sd) / 1.3), 2));
                float3 cloudCol = _CloudColor.rgb * c36 + glow * sunCol * c71 * 0.4;
                float3 col = lerp(baseCol, cloudCol, saturate(c36 * c36)) * _OverallColor.rgb * 1.5 * _EmissiveScale;

                // Exponential height fog integrated to infinity along the view ray.
                float fogAmt = _SkyFogDensity > 0 ? 1 - exp(-_SkyFogDensity / (_SkyFogFalloff * max(d.y, 0.01))) : 0;
                col = lerp(col, _SkyFogColor.rgb, saturate(fogAmt));
                return half4(col, 1);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
