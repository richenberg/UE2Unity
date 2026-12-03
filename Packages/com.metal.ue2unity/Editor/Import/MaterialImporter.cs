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
        enum Slot { None, BaseColor, Normal, ORM, RMA, MSR, Roughness, Metallic, AO, Emissive }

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
                    existing.shader = shader;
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
            foreach (var t in a.textures ?? new List<MatTexture>())
            {
                if (t.texture == null || !texByPath.TryGetValue(t.texture, out var tex)) continue;
                var slot = Classify(t.name, tex);
                if (slot == Slot.None) { unclassified.Add(tex); continue; }
                slots.TryAdd(slot, tex);
            }
            if (!slots.ContainsKey(Slot.BaseColor))
            {
                var guess = unclassified.OrderByDescending(t => t.srgb).FirstOrDefault(t => !t.isNormalMap);
                if (guess != null) slots[Slot.BaseColor] = guess;
            }

            Texture2D Load(ManifestAsset t) =>
                t != null && unityPathOf.TryGetValue(t.uePath, out var p) ? AssetDatabase.LoadAssetAtPath<Texture2D>(p) : null;

            // Base color
            if (slots.TryGetValue(Slot.BaseColor, out var bc)) mat.SetTexture("_BaseMap", Load(bc));
            var tint = a.vectors?.FirstOrDefault(v => Has(v.name, "basecolor", "base color", "albedo", "tint", "diffuse", "surfacecolor") || v.name.ToLowerInvariant() == "color");
            if (tint?.value is { Length: >= 3 })
                mat.SetColor("_BaseColor", new Color(tint.value[0], tint.value[1], tint.value[2], 1f));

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
            if (slots.TryGetValue(Slot.Emissive, out var em))
            {
                mat.SetTexture("_EmissionMap", Load(em));
                mat.SetColor("_EmissionColor", emColor?.value is { Length: >= 3 } ? new Color(emColor.value[0], emColor.value[1], emColor.value[2]) : Color.white);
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
            if (a.twoSided) mat.SetFloat("_Cull", 0f);

            if (slots.Count == 0 && (a.textures?.Count ?? 0) > 0)
                report.Info($"{a.name}: no texture matched a known slot — check the material by hand.");
        }

        static bool Has(string s, params string[] keys)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var l = s.ToLowerInvariant().Replace("_", "");
            return keys.Any(k => l.Contains(k.Replace("_", "")));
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
                if (Has(n, "orm", "arm", "occlusionroughnessmetal", "aoroughnessmetal")) return Slot.ORM;
                if (Has(n, "rma", "roughnessmetallicao", "roughmetalao")) return Slot.RMA;
                if (Has(n, "msr", "metalspecrough")) return Slot.MSR;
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
            var suffix = name.Contains('_') ? name.Substring(name.LastIndexOf('_') + 1).ToLowerInvariant() : "";
            switch (suffix)
            {
                case "n": case "nrm": case "nor": case "normal": return Slot.Normal;
                case "orm": case "arm": case "mrao": return Slot.ORM;
                case "rma": return Slot.RMA;
                case "msr": return Slot.MSR;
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

        static Texture2D WriteLinear(string path, int w, int h, Color32[] px, bool alpha)
        {
            var o = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            o.SetPixels32(px);
            File.WriteAllBytes(path, o.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(o);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(path) is TextureImporter ti)
            {
                ti.sRGBTexture = false;
                ti.alphaSource = alpha ? TextureImporterAlphaSource.FromInput : TextureImporterAlphaSource.None;
                ti.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }
    }
}
