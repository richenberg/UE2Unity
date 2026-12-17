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
            foreach (var t in a.textures ?? new List<MatTexture>())
            {
                if (t.texture == null || !texByPath.TryGetValue(t.texture, out var tex)) continue;
                // Engine/utility textures (T_White, T_WhiteLinear, FlatNormal...) are neutral inputs scaled by
                // scalars in the graph; mapping them would make whole materials metallic or glowing white.
                if (IsUtility(tex)) continue;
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
                var baked = tintMask != null ? BakeTint(stagingDir, dst.Substring(0, dst.Length - 4) + "_BaseColor.png", bc, tintMask, a) : null;
                if (mat.GetTexture("_BaseMap") == null) mat.SetTexture("_BaseMap", baked ?? Load(bc));
                if (baked != null) report.Info($"{a.name}: tint mask baked into the base color.");
            }
            var tint = PickTint(a, baseParam);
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
                mat.SetColor("_EmissionColor", (emColor?.value is { Length: >= 3 } ? new Color(emColor.value[0], emColor.value[1], emColor.value[2]) : Color.white) * emIntensity);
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
            if (Has(a.name, "water") || Has(a.parent, "water")) MakeWater(mat, a, report);
            if (a.twoSided) mat.SetFloat("_Cull", 0f);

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
            var sc = a.vectors?.FirstOrDefault(v => Has(v.name, "scattering", "watercolor", "shallow", "color"));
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
                if (IsUtility(tex) || tex.isNormalMap || IsJunk(t.name, tex)) continue;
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
