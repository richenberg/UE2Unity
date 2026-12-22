using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// Builds URP Lit materials from UE Material / MaterialInstance metadata.
    /// UE material graphs can't be translated; instead textures are classified by parameter
    /// name (then texture-name suffix) and mapped to URP Lit slots. Packed ORM/RMA masks are
    /// repacked into Unity's MetallicSmoothness (R metal, A smoothness) and Occlusion (G) maps.
    /// Runs after textures are imported and before meshes, which remap their slots to these materials.
    /// </summary>
    public static class MaterialImporter
    {
        enum Slot { None, BaseColor, Normal, ORM, RMA, MSR, RAOH, RHAO, Roughness, Metallic, AO, Emissive }

        public static void Import(string stagingDir, List<ManifestAsset> materials, Dictionary<string, ManifestAsset> texByPath,
            Dictionary<string, string> unityPathOf, string outRoot, ConversionState state, bool rulesChanged, ImportReport report)
        {
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) { report.Error("URP Lit shader not found — is URP installed?"); return; }

            foreach (var a in materials)
            {
                var dst = $"{outRoot}/{a.uePath.Substring("/Game/".Length)}.mat";
                unityPathOf[a.uePath] = dst;
                var prev = state.Get(a.uePath);
                var exists = File.Exists(dst);
                if (prev != null && prev.editedInUnity && exists) { report.Protected++; continue; }
                if (!rulesChanged && prev != null && exists && prev.hash == a.hash && !string.IsNullOrEmpty(a.hash)) { report.Unchanged++; continue; }

                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                var mat = new Material(shader) { name = a.name };
                try { Build(mat, a, stagingDir, dst, texByPath, unityPathOf, report); }
                catch (Exception e) { report.Error($"{a.uePath}: {e.Message}"); }

                var existing = AssetDatabase.LoadAssetAtPath<Material>(dst);
                if (existing != null)
                {
                    existing.shader = mat.shader;
                    existing.CopyPropertiesFromMaterial(mat);
                    existing.shaderKeywords = mat.shaderKeywords;
                    existing.renderQueue = mat.renderQueue;
                    EditorUtility.SetDirty(existing);
                    UnityEngine.Object.DestroyImmediate(mat);
                    report.Updated++;
                }
                else { AssetDatabase.CreateAsset(mat, dst); report.Created++; }
                state.Set(a.uePath, dst, a.hash);
            }
            AssetDatabase.SaveAssets();
        }

        static void Build(Material mat, ManifestAsset a, string stagingDir, string dst,
            Dictionary<string, ManifestAsset> texByPath, Dictionary<string, string> unityPathOf, ImportReport report)
        {
            var slots = new Dictionary<Slot, ManifestAsset>();
            var unclassified = new List<ManifestAsset>();
            ManifestAsset tintMask = null;
            bool gradientBaked = false;   // colours already in the texture: no tint on top
            foreach (var t in a.textures ?? new List<MatTexture>())
            {
                if (t.texture == null || !texByPath.TryGetValue(t.texture, out var tex)) continue;
                // Engine/utility textures (T_White, T_WhiteLinear, FlatNormal...) are neutral inputs scaled by
                // scalars in the graph; mapping them would make whole materials metallic or glowing white.
                if (IsUtility(a, tex)) continue;
                if (Has(t.name, "tintmask", "colormask", "idmask", "colorid")) { tintMask ??= tex; continue; }
                // Secondary layers (patterns, decals, detail maps, noise, wind, puddles...) must not steal the main slots.
                if (IsJunk(t.name, tex)) continue;
                var slot = Classify(t.name, tex);
                if (slot == Slot.BaseColor) continue;   // chosen by score below
                if (slot == Slot.None) { unclassified.Add(tex); continue; }
                slots.TryAdd(slot, tex);
            }
            var baseParam = PickBaseColor(a, texByPath, out var bcPick);
            if (bcPick != null) slots[Slot.BaseColor] = bcPick;
            else
            {
                var guess = unclassified.OrderByDescending(t => t.srgb).FirstOrDefault(t => !t.isNormalMap);
                if (guess != null) slots[Slot.BaseColor] = guess;
            }

            Texture2D Load(ManifestAsset t) =>
                t != null && unityPathOf.TryGetValue(t.uePath, out var p) ? AssetDatabase.LoadAssetAtPath<Texture2D>(p) : null;

            // Base color
            if (slots.TryGetValue(Slot.BaseColor, out var bc))
            {
                // Tint-mask materials (ID map + one color per channel): live shader adapter, or bake into the albedo.
                if (tintMask != null && UE2Unity.Editor.Settings.UE2UnitySettings.instance.tintMaskShader && ApplyTintShader(mat, a, Load(bc), Load(tintMask)))
                {
                    report.Info($"{a.name}: tint mask -> UE2Unity/TintMask shader (colors editable).");
                    tintMask = null;
                }
                var splat = BakeSplat(stagingDir, dst.Substring(0, dst.Length - 4) + "_BaseColor.png", a, texByPath);
                if (splat != null)
                {
                    mat.SetTexture("_BaseMap", splat);
                    report.Info($"{a.name}: RGB layer map + 3 tiled layers baked into the base color.");
                }
                var gradient = splat == null && tintMask == null ? BakeGradientMap(stagingDir, dst.Substring(0, dst.Length - 4) + "_BaseColor.png", bc, a, texByPath) : null;
                if (gradient != null)
                {
                    mat.SetTexture("_BaseMap", gradient);
                    gradientBaked = true;
                    report.Info($"{a.name}: gradient map (two colours by a grey texture, stem colour) baked into the base color.");
                }
                var coded = splat == null && tintMask == null && gradient == null ? BakeChannelCoded(stagingDir, dst.Substring(0, dst.Length - 4) + "_BaseColor.png", bc, a) : null;
                if (coded != null)
                {
                    mat.SetTexture("_BaseMap", coded);
                    report.Info($"{a.name}: channel-coded colour map (R/G/B -> colour parameters) baked into the base color.");
                }
                var baked = tintMask != null ? BakeTint(stagingDir, dst.Substring(0, dst.Length - 4) + "_BaseColor.png", bc, tintMask, a) : null;
                if (mat.GetTexture("_BaseMap") == null) mat.SetTexture("_BaseMap", baked ?? Load(bc));
                if (baked != null) report.Info($"{a.name}: tint mask baked into the base color.");
            }
            var tint = gradientBaked ? null : PickTint(a, baseParam);
            if (tint == null && !slots.ContainsKey(Slot.BaseColor) && a.constColors is { Count: > 0 } && a.constColors[0].v is { Length: >= 3 } cv)
                mat.SetColor("_BaseColor", new Color(cv[0], cv[1], cv[2]).gamma);   // flat material: color hard-coded in the graph
            if (tint?.value is { Length: >= 3 })
                mat.SetColor("_BaseColor", new Color(tint.value[0], tint.value[1], tint.value[2], 1f).gamma);   // UE vectors are linear

            // Normal
            if (slots.TryGetValue(Slot.Normal, out var nm))
            {
                mat.SetTexture("_BumpMap", Load(nm));
                mat.EnableKeyword("_NORMALMAP");
            }

            // Metallic / smoothness / occlusion
            float metallic = Scalar(a, 0f, "metal");
            float roughness = Scalar(a, 0.5f, "rough");
            mat.SetFloat("_Metallic", metallic);
            mat.SetFloat("_Smoothness", 1f - roughness);

            // Packed masks: channel index of (metal, rough, ao); -1 = absent.
            ManifestAsset packed = null; (int metal, int rough, int ao) ch = (-1, -1, -1);
            if (slots.TryGetValue(Slot.ORM, out packed)) ch = (2, 1, 0);
            else if (slots.TryGetValue(Slot.RMA, out packed)) ch = (1, 0, 2);
            else if (slots.TryGetValue(Slot.MSR, out packed)) ch = (0, 2, -1);
            else if (slots.TryGetValue(Slot.RAOH, out packed)) ch = (-1, 0, 1);   // stylized packs: Rough / AO / Height
            else if (slots.TryGetValue(Slot.RHAO, out packed)) ch = (-1, 0, 2);
            var rough = slots.GetValueOrDefault(Slot.Roughness);
            var metal = slots.GetValueOrDefault(Slot.Metallic);
            if (packed != null || rough != null || metal != null)
            {
                var basePath = dst.Substring(0, dst.Length - 4);
                var ms = PackMetallicSmoothness(stagingDir, basePath + "_MetallicSmoothness.png", packed, ch.metal, ch.rough, metal, rough, metallic, roughness);
                if (ms != null)
                {
                    mat.SetTexture("_MetallicGlossMap", ms);
                    mat.EnableKeyword("_METALLICSPECGLOSSMAP");
                    mat.SetFloat("_UseMetallicMap", 1f);   // UE2Unity/TintMask
                    mat.SetFloat("_Smoothness", 1f);       // smoothness comes from the map's alpha
                    mat.SetFloat("_SmoothnessTextureChannel", 0f);
                }
                if (packed != null && ch.ao >= 0)
                {
                    var ao = ExtractChannel(stagingDir, basePath + "_Occlusion.png", packed, ch.ao);
                    if (ao != null) { mat.SetTexture("_OcclusionMap", ao); mat.EnableKeyword("_OCCLUSIONMAP"); }
                }
            }
            if (slots.TryGetValue(Slot.AO, out var aoTex))
            {
                mat.SetTexture("_OcclusionMap", Load(aoTex));
                mat.EnableKeyword("_OCCLUSIONMAP");
            }

            // Emission
            var emColor = a.vectors?.FirstOrDefault(v => Has(v.name, "emiss", "emit"));
            var emIntensity = Scalar(a, 1f, "emissiveintensity", "emissionintensity", "emissivestrength", "glowintensity");
            if (slots.TryGetValue(Slot.Emissive, out var em) && emIntensity > 0f)
            {
                mat.SetTexture("_EmissionMap", Load(em));
                // UE emissive is a luminance: x pi like every UE emissive (see EmissiveToUnity); UE vectors are linear.
                var ec = (emColor?.value is { Length: >= 3 } ? new Color(emColor.value[0], emColor.value[1], emColor.value[2]) : Color.white) * emIntensity * EmissiveToUnity;
                mat.SetColor("_EmissionColor", ec.gamma);
                mat.EnableKeyword("_EMISSION");
                mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
            }

            // Surface
            var blend = (a.blendMode ?? "").ToUpperInvariant();
            if (blend.Contains("MASKED"))
            {
                mat.SetFloat("_AlphaClip", 1f);
                mat.SetFloat("_Cutoff", Scalar(a, 0.333f, "opacitymaskclip", "cutoff", "clip"));
                mat.EnableKeyword("_ALPHATEST_ON");
                mat.renderQueue = (int)RenderQueue.AlphaTest;
            }
            else if (blend.Contains("TRANSLUCENT") || blend.Contains("ADDITIVE"))
            {
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", blend.Contains("ADDITIVE") ? 2f : 0f);
                mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                mat.SetFloat("_DstBlend", blend.Contains("ADDITIVE") ? (float)BlendMode.One : (float)BlendMode.OneMinusSrcAlpha);
                mat.SetFloat("_ZWrite", 0f);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }
            Texture2D LoadPath(string uePath) =>
                uePath != null && unityPathOf.TryGetValue(uePath, out var p) ? AssetDatabase.LoadAssetAtPath<Texture2D>(p) : null;
            if (Has(a.name, "water") || Has(a.parent, "water"))
            {
                if (MakeWaterShader(mat, a, LoadPath, report)) return;
                MakeWater(mat, a, report);
            }
            if (Has(a.parent, "cloudcard") || Has(a.name, "cloudcard")) { MakeCloudCard(mat, a, texByPath, LoadPath, report); return; }
            if (Has(a.parent, "/mplanet") || Has(a.name, "miplanet")) { MakePlanet(mat, a, LoadPath, report); return; }
            if (a.twoSided) mat.SetFloat("_Cull", 0f);
            ApplyStylized(mat, a, LoadPath, report);

            if (slots.Count == 0 && (a.textures?.Count ?? 0) > 0)
                report.Info($"{a.name}: no texture matched a known slot — check the material by hand.");
        }

        /// <summary>
        /// UE water materials are opaque graphs (refraction, depth absorption, scattering) that URP Lit cannot
        /// express; the textures are height/normal maps, not colour. Approximate: transparent, smooth surface
        /// in the scattering colour, keeping the normal map.
        /// </summary>
        static void MakeWater(Material mat, ManifestAsset a, ImportReport report)
        {
            // In priority order: "Absorption Color" (orange, what the water removes) also contains "color".
            var sc = new[] { "scattering", "watercolor", "shallow", "color" }
                .Select(k => a.vectors?.FirstOrDefault(v => Has(v.name, k) && !Has(v.name, "absorption", "emissive")))
                .FirstOrDefault(v => v != null);
            var c = sc?.value is { Length: >= 3 } ? new Color(sc.value[0], sc.value[1], sc.value[2]).gamma : new Color(0.1f, 0.4f, 0.5f);
            c.a = 0.75f;
            mat.SetTexture("_BaseMap", null);
            mat.SetColor("_BaseColor", c);
            mat.SetFloat("_Metallic", 0f);
            mat.SetFloat("_Smoothness", 0.95f);
            mat.SetTexture("_MetallicGlossMap", null);
            mat.DisableKeyword("_METALLICSPECGLOSSMAP");
            mat.SetFloat("_AlphaClip", 0f);
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.SetFloat("_Surface", 1f);
            mat.SetFloat("_Blend", 0f);
            mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            mat.SetFloat("_ZWrite", 0f);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.renderQueue = (int)RenderQueue.Transparent;
            report.Info($"{a.name}: water material approximated (transparent, scattering colour, normal map).");
        }

        /// <summary>
        /// Water with a shallow and a deep colour (Dreamscape M_Water_Base and similar) -> UE2Unity/Water: depth colour,
        /// shore-to-deep opacity, two panning wave normals, PBR reflections. UE lengths are in cm.
        /// </summary>
        static bool MakeWaterShader(Material mat, ManifestAsset a, Func<string, Texture2D> load, ImportReport report)
        {
            var sh = Shader.Find("UE2Unity/Water");
            MatVector Vec(params string[] names) => a.vectors?.FirstOrDefault(v => v.value is { Length: >= 3 } && names.Any(n => string.Equals(v.name, n, StringComparison.OrdinalIgnoreCase)));
            var shallow = Vec("water_color", "Water Color", "Shallow Color", "Shallow Water Color");
            var deep = Vec("water_color_deep", "Water Color Deep", "Deep Color", "Deep Water Color");
            if (sh == null || shallow == null || deep == null) return false;
            float Num(float def, params string[] names) => a.scalars?.FirstOrDefault(s => names.Any(n => string.Equals(s.name, n, StringComparison.OrdinalIgnoreCase)))?.value ?? def;
            string TexPath(params string[] names) => a.textures?.FirstOrDefault(t => names.Any(n => string.Equals(t.name, n, StringComparison.OrdinalIgnoreCase)))?.texture;

            mat.shader = sh;
            mat.SetColor("_ShallowColor", new Color(shallow.value[0], shallow.value[1], shallow.value[2]).gamma);   // UE vectors are linear
            mat.SetColor("_DeepColor", new Color(deep.value[0], deep.value[1], deep.value[2]).gamma);
            mat.SetFloat("_DeepDistance", Num(400f, "water_fade_distance") / 100f);
            mat.SetFloat("_ShoreDistance", Num(20f, "shore_fade_distance") / 100f);
            mat.SetFloat("_OpacityShore", Num(0.05f, "opacity_shore"));
            mat.SetFloat("_OpacityMid", Num(0.7f, "opacity_mid"));
            mat.SetFloat("_OpacityDeep", Mathf.Clamp01(Num(1f, "opacity_depth")));
            mat.SetTexture("_WaveMap1", load(TexPath("wave_large_normal", "Large Wave Normal")));
            mat.SetTexture("_WaveMap2", load(TexPath("wave_small_normal", "Small Wave Normal")));
            mat.SetFloat("_WaveScale1", Num(4f, "wave_big_scale"));
            mat.SetFloat("_WaveScale2", Num(2f, "wave_small_scale"));
            mat.SetFloat("_WaveSpeed1", Num(0.013f, "wave_big_speed"));
            mat.SetFloat("_WaveSpeed2", Num(0.013f, "wave_small_speed"));
            var wi = Vec("wave_normal_intensity");
            mat.SetFloat("_WaveStrength", wi != null ? (wi.value[0] + wi.value[1]) * 0.5f : 0.2f);
            mat.SetFloat("_Metallic", Mathf.Clamp01(Num(0.6f, "metallic")));
            mat.SetFloat("_Smoothness", 1f - Mathf.Clamp01(Num(0.15f, "roughness")));
            mat.renderQueue = (int)RenderQueue.Transparent;
            report.Info($"{a.name}: water -> UE2Unity/Water (shallow/deep colour by depth, shore opacity, waves, reflections).");
            return true;
        }

        static bool Switch(ManifestAsset a, bool def, params string[] keys)
        {
            var v = a.switches?.FirstOrDefault(x => Has(x.name, keys));
            return v != null ? v.value : def;
        }

        /// <summary>
        /// Optional project shader (Settings: stylizedShader) for what URP Lit cannot show: wind (World Position Offset),
        /// world-projected textures, a second colour mixed in by a world-space noise texture ("Cloud Color" / "Cloud
        /// Texture", Dreamscape grass and wheat), and the blend of a plant's base into the landscape colour (UE runtime
        /// virtual texture: "VT Gradient" / "Virtual Texture Coverage", the exponent of a bottom-up gradient).
        /// Contract (docs/05-pipeline-materiais.md): _CloudMap, _CloudColor, _CloudAmount, _CloudScale (m), _CloudSpeed (xz),
        /// _TerrainBlend; the landscape colour comes from the UE2Unity TerrainColor component's globals.
        /// </summary>
        static void ApplyStylized(Material mat, ManifestAsset a, Func<string, Texture2D> load, ImportReport report)
        {
            var name = UE2Unity.Editor.Settings.UE2UnitySettings.instance.stylizedShader;
            if (string.IsNullOrEmpty(name) || mat.shader == null || mat.shader.name != "Universal Render Pipeline/Lit") return;
            if (mat.GetFloat("_Surface") > 0.5f) return;   // transparent: water, glass
            var sh = Shader.Find(name);
            if (sh == null) { report.Info($"Stylized shader '{name}' not found; {a.name} stays URP Lit."); return; }

            var cloudTex = a.textures?.FirstOrDefault(t => Has(t.name, "cloudtexture"));
            var cloudCol = a.vectors?.FirstOrDefault(v => Has(v.name, "cloudcolor"));
            bool cloud = cloudTex != null && cloudCol?.value is { Length: >= 3 };
            // Grass master: switch on by default; plants master: off by default (switches come from newer manifests).
            float vt = 0f;
            bool vtFoot = false;   // plants master: the blend is a short skirt at the foot, not the whole plant
            var vtGrad = a.scalars?.FirstOrDefault(x => Has(x.name, "vtgradient"));
            var vtCov = a.scalars?.FirstOrDefault(x => Has(x.name, "virtualtexturecoverage"));
            if (vtGrad != null && Switch(a, true, "virtualtextureenabled")) vt = vtGrad.value;
            else if (vtCov != null && Switch(a, false, "virtualtexturingblend")) { vt = vtCov.value; vtFoot = true; }
            // Whole plant painted by the landscape under it (Orasot M_Grass). Older manifests have no flag: no colour
            // parameter at all plus a "Top Brightness" scalar is the same graph.
            bool fromLandscape = a.baseColorFromLandscape ||
                ((a.vectors == null || a.vectors.Count == 0) && a.scalars != null && a.scalars.Any(x => Has(x.name, "topbrigtness", "topbrightness")));
            if (!(a.wpo || (a.worldTextures?.Count ?? 0) > 0 || cloud || vt > 0 || fromLandscape)) return;

            var emMap = mat.GetTexture("_EmissionMap");
            var emCol = mat.IsKeywordEnabled("_EMISSION") ? mat.GetColor("_EmissionColor") : Color.black;
            mat.shader = sh;   // same-named properties (_BaseMap, _BaseColor, _BumpMap, _Cutoff, _AlphaClip, _Cull) carry over
            if (mat.HasProperty("_EmissionMap")) { mat.SetTexture("_EmissionMap", emMap); mat.SetColor("_EmissionColor", emCol); }
            if (cloud && mat.HasProperty("_CloudMap"))
            {
                mat.SetTexture("_CloudMap", load(cloudTex.texture));
                mat.SetColor("_CloudColor", new Color(cloudCol.value[0], cloudCol.value[1], cloudCol.value[2]).gamma);
                mat.SetFloat("_CloudAmount", 1f);
                mat.SetFloat("_CloudScale", Mathf.Max(Scalar(a, 2000f, "wavescale"), 1f) / 100f);   // cm -> m
                var sp = a.vectors?.FirstOrDefault(v => Has(v.name, "wavespeed"));
                mat.SetVector("_CloudSpeed", sp?.value is { Length: >= 2 } ? new Vector4(sp.value[0], sp.value[1], 0, 0) : Vector4.zero);
            }
            if (mat.HasProperty("_TerrainBlend")) mat.SetFloat("_TerrainBlend", vt);
            if (vtFoot && vt > 0 && mat.HasProperty("_TerrainBlendHeight"))
            {
                // Grass master ("VT Gradient") fades over the whole blade, so its height is the mesh height
                // (FitPlantHeights). The plants master ("Virtual Texture Coverage") only hides the cut at the foot:
                // spreading it over the whole plant painted flowers, weeds and leaf cards with the ground colour and
                // the meadow read as empty grass. Fixed skirt instead, and FitPlantHeights leaves these alone.
                mat.SetFloat("_TerrainBlendHeight",
                    UE2Unity.Editor.Settings.UE2UnitySettings.instance.plantBlendHeight);
                FootBlendMaterials.Add(mat);
            }
            if (fromLandscape && mat.HasProperty("_TerrainTint"))
            {
                mat.SetFloat("_TerrainTint", 1f);
                mat.SetFloat("_TerrainTopBrightness", Scalar(a, 1f, "topbrigtness", "topbrightness"));
                mat.SetColor("_BaseColor", Color.white);
            }
            // Two-sided cut-out foliage: UE lights the back of leaves and petals (two-sided foliage / subsurface).
            bool foliage = a.twoSided && (a.blendMode ?? "").ToUpperInvariant().Contains("MASKED");
            if (mat.HasProperty("_Translucency")) mat.SetFloat("_Translucency", foliage ? 0.6f : 0f);
            report.Info($"{a.name}: stylized shader {name}" + (cloud ? ", world colour noise" : "") + (vt > 0 ? $", landscape colour at the base (gradient {vt:F2})" : "") + (fromLandscape ? ", colour from the landscape" : "") + ".");
        }

        /// <summary>
        /// Contract _TerrainBlendHeight (mesh units): the landscape-colour gradient runs from the pivot (y = 0) to the
        /// top of the tallest mesh using the material. Without it the shader falls back to the texture's V, which is
        /// only right for whole grass blades (atlases put petals mid-texture and the whole flower took the ground colour).
        /// </summary>
        /// <summary>Materials whose landscape blend is a fixed skirt at the foot (plants master): keep their height.</summary>
        static readonly HashSet<Material> FootBlendMaterials = new();

        public static void FitPlantHeights(IEnumerable<string> modelPaths, ImportReport report)
        {
            var height = new Dictionary<Material, float>();
            var seen = new HashSet<Material>();
            foreach (var path in modelPaths.Distinct())
            {
                var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (go == null) continue;
                foreach (var mf in go.GetComponentsInChildren<MeshFilter>(true))
                {
                    var r = mf.GetComponent<MeshRenderer>();
                    if (r == null || mf.sharedMesh == null) continue;
                    float top = mf.sharedMesh.bounds.max.y;
                    foreach (var m in r.sharedMaterials)
                        if (m != null && !FootBlendMaterials.Contains(m) &&
                            m.HasProperty("_TerrainBlendHeight") && m.HasProperty("_TerrainBlend") &&
                            (m.GetFloat("_TerrainBlend") > 0 || (m.HasProperty("_TerrainTint") && m.GetFloat("_TerrainTint") > 0)))
                        {
                            seen.Add(m);
                            height[m] = Mathf.Max(height.TryGetValue(m, out var h) ? h : 0f, top);
                        }
                }
            }
            int off = 0, set = 0;
            foreach (var m in seen)
            {
                float top = height.TryGetValue(m, out var h) ? h : 0f;
                if (top > 0) { m.SetFloat("_TerrainBlendHeight", top); set++; }
                else if (m.GetFloat("_TerrainBlend") > 0)
                {
                    // The mesh does not grow upwards from its pivot (ivy and other things that hang): there is no
                    // bottom-up gradient to blend along, and the texture's V is meaningless on an atlas. Falling back
                    // to V painted whole plants with the ground colour (Dreamscape MI_Vines_Slow went brown on a
                    // bridge over water). No height, no blend.
                    m.SetFloat("_TerrainBlend", 0f); off++;
                }
                EditorUtility.SetDirty(m);
            }
            if (set > 0) report.Info($"Landscape-colour blend: plant height set on {set} materials.");
            if (off > 0) report.Info($"Landscape-colour blend turned off on {off} materials that do not grow up from their pivot (hanging plants).");
        }

        /// <summary>UE emissive / luminance -> Unity value under the fixed-exposure mapping (see SceneImporter.FixedExposureEv).</summary>
        public const float EmissiveToUnity = Mathf.PI;

        static Color Lin(MatVector v, Color fallback) =>
            v?.value is { Length: >= 3 } ? new Color(v.value[0], v.value[1], v.value[2], v.value.Length > 3 ? v.value[3] : 1f) : fallback;

        /// <summary>
        /// Stylized cloud cards (Dreamscape M_CloudCard): translucent two-sided card, colour and opacity from one
        /// gradient texture, UV offset + panning-normal distortion, depth fade. UE2Unity/CloudCard reproduces the graph.
        /// </summary>
        static void MakeCloudCard(Material mat, ManifestAsset a, Dictionary<string, ManifestAsset> texByPath, Func<string, Texture2D> load, ImportReport report)
        {
            var sh = Shader.Find("UE2Unity/CloudCard");
            if (sh == null) { report.Error($"{a.name}: shader UE2Unity/CloudCard not found."); return; }
            mat.shader = sh;
            ManifestAsset Tex(MatTexture t) => t?.texture != null && texByPath.TryGetValue(t.texture, out var x) ? x : null;
            var texs = (a.textures ?? new List<MatTexture>()).Where(t => Tex(t) != null).ToList();
            var normal = texs.FirstOrDefault(t => Tex(t).isNormalMap || Has(Tex(t).name, "_n"));
            var main = texs.FirstOrDefault(t => t != normal);
            mat.SetTexture("_BaseMap", load(main?.texture));
            mat.SetTexture("_DistortMap", load(normal?.texture));
            mat.SetColor("_BaseColor", Lin(a.vectors?.FirstOrDefault(v => Has(v.name, "color")), Color.white).gamma);
            var uvp = a.vectors?.FirstOrDefault(v => Has(v.name, "uvposition"));
            mat.SetVector("_UVPosition", uvp?.value is { Length: >= 2 } ? new Vector4(uvp.value[0], uvp.value[1], 0, 0) : Vector4.zero);
            mat.SetFloat("_DistortTiling", Scalar(a, 1f, "distortionlocation"));
            mat.SetFloat("_DistortSpeed", Scalar(a, 0.01f, "distortionspeed"));
            mat.SetFloat("_DistortIntensity", Scalar(a, 0.1f, "distortintensity"));
            mat.SetFloat("_AlphaDensity", Scalar(a, 1f, "alphadensity"));
            mat.SetFloat("_DepthFade", Mathf.Max(0.01f, Scalar(a, 0f, "depthfade") / 100f));   // cm -> m
            mat.SetFloat("_Cull", a.twoSided ? 0f : 2f);
            mat.renderQueue = (int)RenderQueue.Transparent;
            report.Info($"{a.name}: cloud card -> UE2Unity/CloudCard (gradient texture, distortion, depth fade).");
        }

        /// <summary>Stylized sky planets (Dreamscape M_Planet): unlit translucent, panning surface and clouds, rim glow.</summary>
        static void MakePlanet(Material mat, ManifestAsset a, Func<string, Texture2D> load, ImportReport report)
        {
            var sh = Shader.Find("UE2Unity/Planet");
            if (sh == null) { report.Error($"{a.name}: shader UE2Unity/Planet not found."); return; }
            mat.shader = sh;
            mat.SetTexture("_PlanetTex", load(a.textures?.FirstOrDefault(t => Has(t.name, "planettexture", "surface"))?.texture));
            mat.SetTexture("_CloudTex", load(a.textures?.FirstOrDefault(t => Has(t.name, "cloud"))?.texture));
            mat.SetColor("_PlanetColor", Lin(a.vectors?.FirstOrDefault(v => Has(v.name, "planetcolor")), Color.white).gamma);
            mat.SetColor("_CloudColor", Lin(a.vectors?.FirstOrDefault(v => Has(v.name, "cloudcolor")), Color.white).gamma);
            mat.SetColor("_EdgeColor", Lin(a.vectors?.FirstOrDefault(v => Has(v.name, "edgecolor")), Color.white).gamma);
            mat.SetFloat("_CloudVisibility", Scalar(a, 1f, "cloudvisibility"));
            mat.SetFloat("_PlanetSpeed", Scalar(a, -0.02f, "planetspeed"));
            mat.SetFloat("_CloudSpeed", Scalar(a, 0.002f, "cloudspeed"));
            mat.SetFloat("_Strength", Scalar(a, 200f, "strenght", "strength"));
            mat.SetFloat("_EdgeExponent", Scalar(a, 3f, "edgestrenght", "edgestrength"));
            mat.SetFloat("_GlowAmount", Scalar(a, 1.5f, "glowamount"));
            // UE: lit = dot(1 - LightDirection, N) in UE space; the shader gets that vector in Unity axes.
            var ld = a.vectors?.FirstOrDefault(v => Has(v.name, "lightdirection"));
            var l = ld?.value is { Length: >= 3 } ? new Vector3(1 - ld.value[0], 1 - ld.value[1], 1 - ld.value[2]) : Vector3.up;
            mat.SetVector("_LightDir", new Vector4(l.x, l.z, -l.y, 0));
            mat.SetFloat("_EmissiveScale", EmissiveToUnity);
            mat.renderQueue = (int)RenderQueue.Transparent;
            report.Info($"{a.name}: planet -> UE2Unity/Planet (panning surface and clouds, rim glow).");
        }

        static bool Has(string s, params string[] keys)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var l = s.ToLowerInvariant().Replace("_", "").Replace(" ", "");
            return keys.Any(k => l.Contains(k.Replace("_", "").Replace(" ", "")));
        }

        // Inputs of stylized master materials that are not the surface colour: world-space macro variation,
        // weather layers, wind, hue noise, puddles, gradients. Matched against the parameter and texture names.
        static readonly string[] JunkKeys =
        {
            "pattern", "detail", "logo", "decal", "overlay", "toplayer", "moss", "noise", "wind", "puddle", "hue",
            "variance", "strip", "splatter", "gradient", "snow", "sand", "desert", "sparkle", "distance", "macro",
            "lut", "ramp", "caustic", "cloud", "coverage", "slope", "chroma", "spheremask",
        };
        // Texture-name-only junk ("Color Map" is a fine parameter name, T_Grass_ColorMapVol1 is a world tint lookup).
        static readonly string[] JunkTexKeys = { "colormap", "_cv" };

        /// <summary>A UV checker ("T_Uvmap") is a utility, unless the graph really feeds it to Base Color (a colour palette,
        /// Orasot LowPolyForestVol2).</summary>
        static bool IsUtility(ManifestAsset mat, ManifestAsset tex) =>
            IsUtility(tex) && !(Has(tex.name, "uvmap") && mat.baseColorTextures?.Contains(tex.uePath) == true);

        internal static bool IsUtility(ManifestAsset tex)
        {
            if (tex.uePath != null && tex.uePath.StartsWith("/Engine/")) return true;
            var n = (tex.name ?? "").ToLowerInvariant();
            return Has(tex.uePath, "/utility/") || n is "white" or "black" or "defaulttexture" or "flatnormal"
                || Has(n, "twhite", "tblack", "flatnormal", "defaulttexture", "tuvmap", "baseorm");
        }

        internal static bool IsJunk(string param, ManifestAsset tex) =>
            Has(param, JunkKeys) || Has(tex.name, JunkKeys) || JunkTexKeys.Any(k => (tex.name ?? "").ToLowerInvariant().Contains(k));

        static readonly HashSet<string> GenericTokens = new()
            { "mi", "m", "t", "mat", "bc", "c", "d", "n", "r", "orm", "basecolor", "albedo", "diffuse", "color", "inst", "master", "texture", "map" };

        /// <summary>Meaningful words of an asset name: MI_RockSpire_Rocks -> {rock, spire, rocks}.</summary>
        static HashSet<string> Tokens(string name)
        {
            var spaced = System.Text.RegularExpressions.Regex.Replace(name ?? "", "([a-z])([A-Z])", "$1_$2");
            return new HashSet<string>(spaced.Split('_', ' ', '-')
                .Select(p => p.ToLowerInvariant())
                .Where(p => p.Length >= 3 && !p.All(char.IsDigit) && !GenericTokens.Contains(p)));
        }

        static string Suffix(string name)
        {
            var t = (name ?? "").Split('_').Where(x => x.Length > 0 && !x.All(char.IsDigit)).ToArray();
            return t.Length > 1 ? t[^1].ToLowerInvariant() : "";
        }

        static readonly string[] NonColorSuffixes =
            { "n", "nrm", "normal", "orm", "arm", "rma", "msr", "raoh", "rhao", "r", "rough", "m", "ao", "e", "h", "height", "disp", "mask", "o", "op", "opacity", "alpha", "emissive" };
        static readonly string[] ColorSuffixes = { "bc", "c", "d", "albedo", "diffuse", "basecolor", "col", "color" };

        /// <summary>
        /// Picks the surface colour texture of a (usually stylized, many-input) master material by score instead of
        /// "first parameter containing color": colour suffix (_BC/_C/_D), parameter name, sRGB, and words shared with the
        /// material's own name (MI_TreeLeaves_01 -> T_Leaves_Round_01_C, not the bark). Masked materials whose only
        /// colour input is a mask (leaf cut-outs tinted by a vector) fall back to that mask. Returns the parameter name.
        /// </summary>
        static string PickBaseColor(ManifestAsset a, Dictionary<string, ManifestAsset> texByPath, out ManifestAsset pick)
        {
            pick = null;
            string param = null; int best = int.MinValue;
            var matTokens = Tokens(a.name);
            foreach (var t in a.textures ?? new List<MatTexture>())
            {
                if (t.texture == null || !texByPath.TryGetValue(t.texture, out var tex)) continue;
                if (IsUtility(a, tex) || tex.isNormalMap || IsJunk(t.name, tex)) continue;
                if (Has(t.name, "normal", "rough", "metal", "occlusion", "emiss", "height", "opacity", "alpha", "specular", "mask") || HasWord(t.name, "orm", "arm", "rma", "msr", "raoh", "rhao")) continue;
                var sx = Suffix(tex.name);
                if (NonColorSuffixes.Contains(sx)) continue;
                int s = 0;
                if (ColorSuffixes.Contains(sx)) s += 3;
                if (Has(t.name, "basecolor", "albedo", "diffuse")) s += 3;
                else if (Has(t.name, "color", "colour", "texture", "tex")) s += 1;
                if (tex.srgb) s += 1;
                s += 2 * Tokens(tex.name).Count(matTokens.Contains);
                if (string.IsNullOrEmpty(t.name)) s -= 1;
                // The graph says which textures reach Base Color: one that does not is never the albedo.
                if (a.baseColorTextures is { Count: > 0 } && !a.baseColorTextures.Contains(t.texture)) s -= 10;
                if (s > best) { best = s; pick = tex; param = t.name; }
            }
            if (pick == null && (a.blendMode ?? "").ToUpperInvariant().Contains("MASKED"))
            {
                foreach (var t in a.textures ?? new List<MatTexture>())
                    if (t.texture != null && texByPath.TryGetValue(t.texture, out var tex) && !IsUtility(tex) && !tex.isNormalMap
                        && Has(t.name, "mask", "opacity", "leaf") && !Has(t.name, JunkKeys))
                    { pick = tex; param = t.name; break; }
            }
            return param;
        }

        static readonly string[] TintJunk =
            { "reflection", "emiss", "sss", "subsurface", "wind", "moss", "snow", "sparkle", "desert", "distant", "gradient", "stem",
              "overlay", "strip", "fresnel", "rim", "fog", "direction", "offgrass", "coverage", "puddle", "water", "sand", "dirt" };

        /// <summary>
        /// The vector that tints the chosen base texture: one sharing a word with the texture's parameter
        /// ("Rock Texture" -> "Rock Tint"), else a generic base-colour / tint vector. Weather/reflection/SSS vectors are ignored.
        /// </summary>
        static MatVector PickTint(ManifestAsset a, string baseParam)
        {
            var cands = (a.vectors ?? new List<MatVector>()).Where(v => v.value is { Length: >= 3 } && !Has(v.name, TintJunk)).ToList();
            // Vertex-gradient leaves (Orasot M_Master_Leaf): "BaseColor" is the near-black inside of the crown and
            // "GradientColor" the lit outside that covers most of it; BaseColor alone made whole trees black.
            var gradColor = cands.FirstOrDefault(v => Has(v.name, "gradientcolor"));
            if (gradColor != null && a.scalars != null && a.scalars.Any(x => Has(x.name, "gradientheight"))) return gradColor;
            var pTokens = Tokens(baseParam);
            pTokens.ExceptWith(new[] { "texture", "tex", "map", "color", "colour" });
            var related = cands.FirstOrDefault(v => Has(v.name, "tint", "color", "colour") && Tokens(v.name).Any(pTokens.Contains));
            if (related != null) return related;
            return cands.FirstOrDefault(v => Has(v.name, "basecolor", "albedo", "diffuse", "surfacecolor", "colortint", "leafcolor", "texturetint"))
                ?? cands.FirstOrDefault(v => (v.name ?? "").Trim().ToLowerInvariant() is "color" or "tint");
        }

        /// <summary>Whole-word match on the name's words (split on separators and camelCase).</summary>
        static bool HasWord(string s, params string[] keys)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var spaced = System.Text.RegularExpressions.Regex.Replace(s, "([a-z])([A-Z])", "$1_$2");
            return spaced.Split('_', ' ', '-', '.').Select(w => w.ToLowerInvariant()).Any(keys.Contains);
        }

        static float Scalar(ManifestAsset a, float def, params string[] keys)
        {
            var v = a.scalars?.FirstOrDefault(x => Has(x.name, keys));
            return v != null ? v.value : def;
        }

        static Slot Classify(string param, ManifestAsset tex)
        {
            if (tex.isNormalMap) return Slot.Normal;
            Slot? byName(string n)
            {
                if (Has(n, "normal")) return Slot.Normal;
                // Short pack names only as whole words: "Color Map" contains "orm", "Normal" contains "rma".
                if (HasWord(n, "orm", "arm", "mrao") || Has(n, "occlusionroughnessmetal", "aoroughnessmetal")) return Slot.ORM;
                if (HasWord(n, "rma") || Has(n, "roughnessmetallicao", "roughmetalao")) return Slot.RMA;
                if (HasWord(n, "msr") || Has(n, "metalspecrough")) return Slot.MSR;
                if (HasWord(n, "raoh")) return Slot.RAOH;
                if (HasWord(n, "rhao")) return Slot.RHAO;
                if (Has(n, "rough")) return Slot.Roughness;
                if (Has(n, "metal")) return Slot.Metallic;
                if (Has(n, "ambientocclusion", "occlusion")) return Slot.AO;
                if (Has(n, "emiss", "emit", "glow")) return Slot.Emissive;
                if (Has(n, "basecolor", "albedo", "diffuse", "color", "colour")) return Slot.BaseColor;
                return null;
            }
            var s = byName(param);
            if (s != null) return s.Value;

            var name = tex.name ?? "";
            // Last non-numeric token: T_RockSurface_D_02 -> "d".
            var tokens = name.Split('_').Where(x => x.Length > 0 && !x.All(char.IsDigit)).ToArray();
            var suffix = tokens.Length > 1 ? tokens[^1].ToLowerInvariant() : "";
            switch (suffix)
            {
                case "n": case "nrm": case "nor": case "normal": return Slot.Normal;
                case "orm": case "arm": case "mrao": return Slot.ORM;
                case "rma": return Slot.RMA;
                case "msr": return Slot.MSR;
                case "raoh": return Slot.RAOH;
                case "rhao": return Slot.RHAO;
                case "r": case "rough": case "roughness": return Slot.Roughness;
                case "m": case "metal": case "metallic": return Slot.Metallic;
                case "ao": case "occ": return Slot.AO;
                case "e": case "emissive": case "emission": return Slot.Emissive;
                case "d": case "bc": case "c": case "albedo": case "diffuse": case "basecolor": case "col": return Slot.BaseColor;
            }
            return byName(name) ?? Slot.None;
        }

        // ---- texture packing -------------------------------------------------------------

        static Texture2D ReadSource(string stagingDir, ManifestAsset t)
        {
            if (t == null || string.IsNullOrEmpty(t.file)) return null;
            var p = Path.Combine(stagingDir, t.file);
            if (!File.Exists(p)) return null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            return tex.LoadImage(File.ReadAllBytes(p)) ? tex : null;
        }

        static float Sample(Texture2D t, int ch, float u, float v)
        {
            var c = t.GetPixelBilinear(u, v);
            return ch switch { 0 => c.r, 1 => c.g, 2 => c.b, _ => c.a };
        }

        static Texture2D PackMetallicSmoothness(string stagingDir, string path, ManifestAsset packed, int metalCh, int roughCh,
            ManifestAsset metalTex, ManifestAsset roughTex, float metalDefault, float roughDefault)
        {
            var p = ReadSource(stagingDir, packed);
            var m = ReadSource(stagingDir, metalTex);
            var r = ReadSource(stagingDir, roughTex);
            var size = new[] { p, m, r }.Where(x => x != null).Select(x => Math.Max(x.width, x.height)).DefaultIfEmpty(0).Max();
            if (size == 0) return null;
            var refTex = p ?? m ?? r;
            int w = refTex.width, h = refTex.height;
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                float metal = m != null ? Sample(m, 0, u, v) : p != null && metalCh >= 0 ? Sample(p, metalCh, u, v) : metalDefault;
                float rough = r != null ? Sample(r, 0, u, v) : p != null && roughCh >= 0 ? Sample(p, roughCh, u, v) : roughDefault;
                byte mb = (byte)(Mathf.Clamp01(metal) * 255f);
                px[y * w + x] = new Color32(mb, mb, mb, (byte)(Mathf.Clamp01(1f - rough) * 255f));
            }
            foreach (var t in new[] { p, m, r }) if (t != null) UnityEngine.Object.DestroyImmediate(t);
            return WriteLinear(path, w, h, px, true);
        }

        static readonly string[] TintChannels = { "R", "G", "B", "A", "Y", "M", "C" };

        static bool ApplyTintShader(Material mat, ManifestAsset a, Texture2D albedo, Texture2D mask)
        {
            var sh = Shader.Find("UE2Unity/TintMask");
            var cols = TintChannels.Select(n => ChannelColor(a, n)).ToArray();
            if (sh == null || mask == null || cols.Count(c => c != null) < 2) return false;
            mat.shader = sh;   // properties with matching names (_BumpMap, _Cutoff, ...) are kept
            mat.SetTexture("_BaseMap", albedo);
            mat.SetTexture("_TintMask", mask);
            for (int i = 0; i < TintChannels.Length; i++)
            {
                var c = cols[i];
                // UE LinearColor -> Unity color property (gamma; converted back to linear by the engine).
                var col = c == null ? new Color(1, 1, 1, 0) : new Color(c.value[0], c.value[1], c.value[2]).gamma;
                col.a = c == null ? 0f : c.value.Length >= 4 ? c.value[3] : 1f;
                mat.SetColor("_Tint" + TintChannels[i], col);
            }
            mat.SetFloat("_UseOverlaps", cols.Skip(4).Any(c => c != null) ? 1f : 0f);
            mat.SetFloat("_UseAlphaChannel", cols[3] != null ? 1f : 0f);
            return true;
        }

        static MatVector ChannelColor(ManifestAsset a, string ch) =>
            a.vectors?.FirstOrDefault(v => v.value is { Length: >= 3 } && v.name != null &&
                (v.name.Trim() == ch || v.name.StartsWith(ch + ":") || v.name.StartsWith(ch + " :")));

        /// <summary>albedo * Σ(mask weight × channel color). Y/M/C are the two-channel overlaps (R+G, R+B, G+B).</summary>
        static Texture2D BakeTint(string stagingDir, string path, ManifestAsset albedo, ManifestAsset mask, ManifestAsset a)
        {
            var names = new[] { "R", "G", "B", "A", "Y", "M", "C" };
            var cols = names.Select(n => ChannelColor(a, n)).ToArray();
            if (cols.Count(c => c != null) < 2) return null;   // not a tint-mask material we understand
            var gamma = cols.Select(c => c == null ? (Color?)null
                // Alpha is the blend strength ("Tint (RGB) / Blend (A)"): 0 leaves the albedo untouched.
                : Color.Lerp(Color.white, new Color(Mathf.LinearToGammaSpace(c.value[0]), Mathf.LinearToGammaSpace(c.value[1]), Mathf.LinearToGammaSpace(c.value[2])),
                    c.value.Length >= 4 ? Mathf.Clamp01(c.value[3]) : 1f)).ToArray();

            var d = ReadSource(stagingDir, albedo);
            var mk = ReadSource(stagingDir, mask);
            if (d == null || mk == null) return null;
            int w = d.width, h = d.height;
            var px = new Color32[w * h];
            var src = d.GetPixels32();
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var m = mk.GetPixelBilinear((x + 0.5f) / w, (y + 0.5f) / h);
                float wy = Mathf.Min(m.r, m.g), wm = Mathf.Min(m.r, m.b), wc = Mathf.Min(m.g, m.b);
                if (gamma[4] == null) wy = 0; if (gamma[5] == null) wm = 0; if (gamma[6] == null) wc = 0;
                var wts = new[] { Mathf.Max(0, m.r - wy - wm), Mathf.Max(0, m.g - wy - wc), Mathf.Max(0, m.b - wm - wc), gamma[3] != null ? m.a : 0f, wy, wm, wc };
                Color tint = Color.black; float sum = 0;
                for (int i = 0; i < 7; i++) if (gamma[i] != null && wts[i] > 0) { tint += gamma[i].Value * wts[i]; sum += wts[i]; }
                if (sum < 1f) tint += Color.white * (1f - sum); else tint /= sum;
                var s = src[y * w + x];
                px[y * w + x] = new Color32((byte)(s.r * tint.r), (byte)(s.g * tint.g), (byte)(s.b * tint.b), s.a);
            }
            UnityEngine.Object.DestroyImmediate(d); UnityEngine.Object.DestroyImmediate(mk);
            return WriteLinear(path, w, h, px, true, srgb: true);
        }

        /// <summary>
        /// Distant-terrain splat (Dreamscape M_DistantTerrains): an "RGB Map" over the mesh UVs picks between three layer
        /// textures tiled by "Tiling": base = lerp(lerp(Layer 03, Layer 01, contrast(R)), Layer 02, contrast(G)), with
        /// UE's CheapContrast. Baked once (blended in linear) since the stylized shader has a single base map.
        /// </summary>
        static Texture2D BakeSplat(string stagingDir, string path, ManifestAsset a, Dictionary<string, ManifestAsset> texByPath)
        {
            ManifestAsset Tex(string n)
            {
                var t = a.textures?.FirstOrDefault(x => string.Equals(x.name, n, StringComparison.OrdinalIgnoreCase));
                return t != null && texByPath.TryGetValue(t.texture, out var m) ? m : null;
            }
            float Num(string n, float def) => a.scalars?.FirstOrDefault(x => string.Equals(x.name, n, StringComparison.OrdinalIgnoreCase))?.value ?? def;
            var mapA = Tex("RGB Map"); var l1A = Tex("Layer 01"); var l2A = Tex("Layer 02"); var l3A = Tex("Layer 03");
            if (mapA == null || l1A == null || l2A == null || l3A == null) return null;
            var map = ReadSource(stagingDir, mapA); var l1 = ReadSource(stagingDir, l1A); var l2 = ReadSource(stagingDir, l2A); var l3 = ReadSource(stagingDir, l3A);
            try
            {
                if (map == null || l1 == null || l2 == null || l3 == null) return null;
                foreach (var t in new[] { map, l1, l2, l3 }) { t.wrapMode = TextureWrapMode.Repeat; t.filterMode = FilterMode.Bilinear; }
                float tiling = Num("Tiling", 1f), c1 = Num("Layer 01 Contrast", 1f), c2 = Num("Layer 02 Contrast", 1f);
                // Enough texels per layer tile to keep some detail at a distance.
                int size = Mathf.Clamp(Mathf.NextPowerOfTwo(Mathf.CeilToInt(tiling * 128)), 1024, 4096);
                float Contrast(float x, float c) => Mathf.Clamp01(Mathf.Lerp(-c, 1f + c, x));
                Color Lin(Color c) => new Color(Mathf.GammaToLinearSpace(c.r), Mathf.GammaToLinearSpace(c.g), Mathf.GammaToLinearSpace(c.b), 1f);
                var px = new Color32[size * size];
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size, v = (y + 0.5f) / size;
                    var m = map.GetPixelBilinear(u, v);
                    float tu = u * tiling, tv = v * tiling;
                    var c = Color.Lerp(Lin(l3.GetPixelBilinear(tu, tv)), Lin(l1.GetPixelBilinear(tu, tv)), Contrast(m.r, c1));
                    c = Color.Lerp(c, Lin(l2.GetPixelBilinear(tu, tv)), Contrast(m.g, c2));
                    px[y * size + x] = new Color(Mathf.LinearToGammaSpace(c.r), Mathf.LinearToGammaSpace(c.g), Mathf.LinearToGammaSpace(c.b), 1f);
                }
                return WriteLinear(path, size, size, px, false, srgb: true);
            }
            finally
            {
                foreach (var t in new[] { map, l1, l2, l3 }) if (t != null) UnityEngine.Object.DestroyImmediate(t);
            }
        }

        /// <summary>
        /// Channel-coded colour maps (Dreamscape billboards and similar): the texture is not an albedo; each channel is
        /// the weight of a colour parameter ("R Color", "G Color", "B Color"; "R Color Bottom"/"Top" = vertical gradient).
        /// colour = Σ channel × colour (linear), alpha kept for the cutout.
        /// </summary>
        /// <summary>
        /// Plant-master materials (Dreamscape M_Plants_Master and similar stylized packs), as the UE graph does it:
        /// petal = lerp("Color Gradient 01", "02", Gradient Map) (or "Color Tint" when "Uses Gradient Map?" is off)
        /// times the grey base texture; stem = "Stem Color" times the base texture; the "Flower Mask" picks petal or
        /// stem ("Has Stem?"). All textures are sRGB in UE, so they are linearised before the maths. The landscape
        /// blend at the plant's foot (runtime virtual texture) stays in the shader (_TerrainBlend).
        /// </summary>
        static Texture2D BakeGradientMap(string stagingDir, string path, ManifestAsset albedo, ManifestAsset a,
            Dictionary<string, ManifestAsset> texByPath)
        {
            bool Switch(string key, bool def)
            {
                var sw = a.switches?.FirstOrDefault(x => Has(x.name, key));
                return sw == null ? def : sw.value;
            }
            ManifestAsset Tex(string key)
            {
                var t = a.textures?.FirstOrDefault(x => Has(x.name, key) && x.texture != null && texByPath.ContainsKey(x.texture));
                return t == null ? null : texByPath[t.texture];
            }
            MatVector Vec(params string[] keys) => a.vectors?.FirstOrDefault(v => v.value is { Length: >= 3 } && keys.All(k => Has(v.name, k)));
            Color Col(MatVector v) => new Color(v.value[0], v.value[1], v.value[2], 1f);   // linear

            bool usesGradient = Switch("usesgradientmap", true);
            var gradTex = usesGradient ? Tex("gradientmap") : null;
            var v1 = Vec("gradient", "01") ?? Vec("gradient", "1");
            var v2 = Vec("gradient", "02") ?? Vec("gradient", "2");
            var tintV = Vec("color", "tint");
            var maskTex = Tex("flowermask");
            var stemV = Switch("hasstem", false) && maskTex != null ? Vec("stem", "color") : null;
            bool gradient = gradTex != null && v1 != null && v2 != null;
            // Only this graph's shape: a gradient map, or a flower mask with a stem colour and a tint.
            if (!gradient && !(stemV != null && tintV != null)) return null;
            Color c1 = gradient ? Col(v1) : Color.white, c2 = gradient ? Col(v2) : Color.white;
            Color tint = tintV != null ? Col(tintV) : Color.white;

            var src = ReadSource(stagingDir, albedo);
            var grad = gradient ? ReadSource(stagingDir, gradTex) : null;
            var mask = stemV != null ? ReadSource(stagingDir, maskTex) : null;
            void Free() { foreach (var t in new[] { src, grad, mask }) if (t) UnityEngine.Object.DestroyImmediate(t); }
            if (src == null || (gradient && grad == null) || (stemV != null && mask == null)) { Free(); return null; }
            int w = src.width, h = src.height;
            var s = src.GetPixels();
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var m = s[y * w + x];
                float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                float b = Mathf.GammaToLinearSpace(m.r);
                var petal = gradient ? Color.Lerp(c1, c2, Mathf.GammaToLinearSpace(grad.GetPixelBilinear(u, v).r)) : tint;
                var c = petal * b;
                if (stemV != null)
                    c = Color.Lerp(Col(stemV) * b, c, Mathf.GammaToLinearSpace(mask.GetPixelBilinear(u, v).r));
                px[y * w + x] = new Color(Mathf.LinearToGammaSpace(c.r), Mathf.LinearToGammaSpace(c.g), Mathf.LinearToGammaSpace(c.b), m.a);
            }
            Free();
            return WriteLinear(path, w, h, px, true, srgb: true);
        }

        static Texture2D BakeChannelCoded(string stagingDir, string path, ManifestAsset albedo, ManifestAsset a)
        {
            MatVector V(string n) => a.vectors?.FirstOrDefault(v => v.value is { Length: >= 3 } && string.Equals(v.name?.Trim(), n, StringComparison.OrdinalIgnoreCase));
            var ch = new[] { "R", "G", "B" };
            var bottom = ch.Select(c => V(c + " Color Bottom") ?? V(c + " Color")).ToArray();
            var top = ch.Select(c => V(c + " Color Top") ?? V(c + " Color")).ToArray();
            // Needs at least two channel colours, or it is a plain tint.
            if (bottom.Count(b => b != null) < 2) return null;
            Color Col(MatVector v) => v == null ? Color.clear : new Color(v.value[0], v.value[1], v.value[2], 1f);
            var lo = bottom.Select(Col).ToArray(); var hi = top.Select(Col).ToArray();
            var src = ReadSource(stagingDir, albedo);
            if (src == null) return null;
            int w = src.width, h = src.height;
            var s = src.GetPixels();
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
            {
                float v = (y + 0.5f) / h;   // 0 = bottom of the card
                var c0 = Color.Lerp(lo[0], hi[0], v); var c1 = Color.Lerp(lo[1], hi[1], v); var c2 = Color.Lerp(lo[2], hi[2], v);
                for (int x = 0; x < w; x++)
                {
                    var m = s[y * w + x];
                    var c = c0 * m.r + c1 * m.g + c2 * m.b;   // linear
                    px[y * w + x] = new Color(Mathf.LinearToGammaSpace(c.r), Mathf.LinearToGammaSpace(c.g), Mathf.LinearToGammaSpace(c.b), m.a);
                }
            }
            UnityEngine.Object.DestroyImmediate(src);
            return WriteLinear(path, w, h, px, true, srgb: true);
        }

        static Texture2D ExtractChannel(string stagingDir, string path, ManifestAsset src, int channel)
        {
            var t = ReadSource(stagingDir, src);
            if (t == null) return null;
            var c = t.GetPixels32();
            var px = new Color32[c.Length];
            for (int i = 0; i < c.Length; i++)
            {
                var b = channel switch { 0 => c[i].r, 1 => c[i].g, 2 => c[i].b, _ => c[i].a };
                px[i] = new Color32(b, b, b, 255);
            }
            int w = t.width, h = t.height;
            UnityEngine.Object.DestroyImmediate(t);
            return WriteLinear(path, w, h, px, false);
        }

        static Texture2D WriteLinear(string path, int w, int h, Color32[] px, bool alpha, bool srgb = false)
        {
            var o = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            o.SetPixels32(px);
            File.WriteAllBytes(path, o.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(o);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(path) is TextureImporter ti)
            {
                ti.sRGBTexture = srgb;
                ti.alphaSource = alpha ? TextureImporterAlphaSource.FromInput : TextureImporterAlphaSource.None;
                ti.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }
    }
}
