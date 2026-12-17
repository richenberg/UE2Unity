using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// UE Landscape -> Unity Terrain. The exporter samples heights (float cm, UE world Z) on a
    /// (2^n+1)² grid and each paint layer as 8-bit weights. Layer textures come from the landscape
    /// material by naming convention: a texture parameter whose name contains the layer name
    /// ("Sand_Diffuse", "Sand_Normal", "Sand_RAOH"), and a scalar with the layer name and "til"
    /// for the tile size.
    /// UE (x, y) -> Unity (x, -y): Unity terrain rows run along -UE Y, so rows are flipped.
    /// </summary>
    public static class TerrainImporter
    {
        public static void Build(string stagingDir, SceneLandscape land, Dictionary<string, ManifestAsset> byPath,
            Dictionary<string, string> unityPathOf, string basePath, Transform parent, ImportReport report)
        {
            int res = land.heightRes;
            var raw = File.ReadAllBytes(Path.Combine(stagingDir, land.heightFile));
            var h = new float[res * res];
            Buffer.BlockCopy(raw, 0, h, 0, Math.Min(raw.Length, h.Length * 4));
            float lo = h.Min(), hi = h.Max(), range = Mathf.Max(hi - lo, 1f);

            var data = new TerrainData { heightmapResolution = res };
            data.size = new Vector3(land.size[0] / 100f, range / 100f, land.size[1] / 100f);
            var hm = new float[res, res];
            for (int j = 0; j < res; j++)          // UE row (y ascending)
            for (int i = 0; i < res; i++)
                hm[res - 1 - j, i] = (h[j * res + i] - lo) / range;
            data.SetHeights(0, 0, hm);

            var dataPath = basePath + "_TerrainData.asset";
            Directory.CreateDirectory(Path.GetDirectoryName(dataPath));
            AssetDatabase.DeleteAsset(dataPath);
            AssetDatabase.CreateAsset(data, dataPath);

            // Paint layers
            byPath.TryGetValue(land.material ?? "", out var mat);
            var tl = new List<TerrainLayer>();
            var weights = new List<byte[]>();
            foreach (var l in land.layers)
            {
                var file = Path.Combine(stagingDir, l.file);
                if (!File.Exists(file)) continue;
                tl.Add(MakeLayer(l.name, land.layers.Select(x => x.name).ToList(), mat, byPath, unityPathOf, basePath, report));
                weights.Add(File.ReadAllBytes(file));
            }
            if (tl.Count > 0)
            {
                int wr = land.weightRes;
                data.alphamapResolution = wr;
                data.terrainLayers = tl.ToArray();
                var am = new float[wr, wr, tl.Count];
                for (int j = 0; j < wr; j++)
                for (int i = 0; i < wr; i++)
                {
                    float sum = 0;
                    for (int k = 0; k < tl.Count; k++) sum += weights[k][j * wr + i];
                    for (int k = 0; k < tl.Count; k++)
                        am[wr - 1 - j, i, k] = sum > 0 ? weights[k][j * wr + i] / sum : (k == 0 ? 1 : 0);
                }
                data.SetAlphamaps(0, 0, am);
            }
            EditorUtility.SetDirty(data);
            AssetDatabase.SaveAssets();

            var go = Terrain.CreateTerrainGameObject(data);
            go.name = land.name;
            go.transform.SetParent(parent, false);
            // Terrain origin = its min corner: UE (minX, maxY) in Unity coordinates.
            go.transform.position = new Vector3(land.min[0] / 100f, lo / 100f, -(land.min[1] + land.size[1]) / 100f);
            var terrain = go.GetComponent<Terrain>();
            terrain.heightmapPixelError = 3;
            terrain.basemapDistance = 150;
            terrain.drawInstanced = true;
            report.Info($"{land.name}: terrain {data.size.x:F0}x{data.size.z:F0} m, {res}² heights ({lo / 100f:F1}..{hi / 100f:F1} m), {tl.Count} layers.");
        }

        static TerrainLayer MakeLayer(string name, List<string> allNames, ManifestAsset mat, Dictionary<string, ManifestAsset> byPath,
            Dictionary<string, string> unityPathOf, string basePath, ImportReport report)
        {
            var path = $"{basePath}_Layer_{name}.terrainlayer";
            var layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(path);
            if (layer == null) { layer = new TerrainLayer(); AssetDatabase.CreateAsset(layer, path); }

            // Noise, wind, colour-map lookups and other stylized extras named after the layer are not its surface.
            bool Useful(MatTexture t) => !byPath.TryGetValue(t.texture, out var ta) || (!MaterialImporter.IsUtility(ta) && !MaterialImporter.IsJunk(t.name, ta));

            // A layer without its own textures ("GrassOnly") borrows from the layer its name contains.
            var own = Textures(mat, name, allNames).Where(Useful).ToList();
            if (own.Count == 0)
            {
                var donor = allNames.Where(n => n != name && name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)
                                    .OrderByDescending(n => n.Length).FirstOrDefault();
                if (donor != null) { own = Textures(mat, donor, allNames).Where(Useful).ToList(); report.Info($"Terrain layer {name}: no textures, using {donor}'s."); }
            }

            Texture2D Load(MatTexture t) =>
                t != null && unityPathOf.TryGetValue(t.texture, out var p) ? AssetDatabase.LoadAssetAtPath<Texture2D>(p) : null;
            int ColorScore(MatTexture t)
            {
                var tn = byPath.TryGetValue(t.texture, out var ta) ? ta.name ?? "" : "";
                var sx = tn.Split('_').LastOrDefault(x => x.Length > 0 && !x.All(char.IsDigit))?.ToLowerInvariant();
                return (Has(t.name, "diffuse", "albedo", "basecolor", "color") ? 2 : 0) + (sx is "bc" or "c" or "d" or "albedo" or "basecolor" ? 2 : 0);
            }
            var diffuse = own.Where(t => !Has(t.name, "normal", "raoh", "rhao", "orm", "mask", "rough", "metal", "height", "spec"))
                             .OrderByDescending(ColorScore).FirstOrDefault();
            var normal = own.FirstOrDefault(t => Has(t.name, "normal"));
            var packed = own.FirstOrDefault(t => Has(t.name, "raoh", "rhao", "orm", "arm"));

            // What the landscape graph feeds this layer (LandscapeLayerBlend input): a flat colour or a texture.
            var input = mat?.landscapeLayers?.FirstOrDefault(x => string.Equals(x.name, name, StringComparison.OrdinalIgnoreCase));
            Texture2D diffuseTex = Load(diffuse);
            bool flat = false;
            if (diffuseTex == null && input != null)
            {
                if (input.color is { Length: >= 3 })
                {
                    diffuseTex = SolidTexture(new Color(input.color[0], input.color[1], input.color[2]), $"{basePath}_Layer_{name}_Color.png");
                    flat = true;
                    report.Info($"Terrain layer {name}: flat colour from the landscape graph{(string.IsNullOrEmpty(input.param) ? "" : $" ({input.param})")}.");
                }
                else if (!string.IsNullOrEmpty(input.texture) && byPath.TryGetValue(input.texture, out var it) && !MaterialImporter.IsUtility(it))
                    diffuseTex = Load(new MatTexture { name = input.param, texture = input.texture });
            }

            layer.diffuseTexture = diffuseTex;
            // Per-layer tint vector ("Grass Tint", "Rock Tint"): URP terrain multiplies the diffuse by diffuseRemapMax.
            var tint = flat ? null : mat?.vectors?.Where(v => v.value is { Length: >= 3 } && v.name.StartsWith(name, StringComparison.OrdinalIgnoreCase) && Has(v.name, "tint", "color"))
                .OrderByDescending(v => Has(v.name, "tint")).FirstOrDefault();
            layer.diffuseRemapMin = Vector4.zero;
            layer.diffuseRemapMax = tint != null ? new Vector4(tint.value[0], tint.value[1], tint.value[2], 1f) : Vector4.one;
            layer.normalMapTexture = Load(normal);
            layer.normalScale = 1f;
            if (packed != null) layer.maskMapTexture = MaskMap(Load(packed), packed.name, $"{basePath}_Layer_{name}_Mask.png");
            layer.smoothness = 0.1f;
            layer.metallic = 0f;

            // Tile size: "<Layer>_Tilling" style scalar, taken as metres (UE stylized packs: world-aligned UVs).
            var til = mat?.scalars?.FirstOrDefault(s => s.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 && Has(s.name, "til", "scale", "size"));
            float tile = til != null && til.value > 0.1f && til.value < 200f ? til.value : 4f;
            layer.tileSize = new Vector2(tile, tile);
            EditorUtility.SetDirty(layer);
            return layer;
        }

        static List<MatTexture> Textures(ManifestAsset mat, string layer, List<string> all) =>
            mat?.textures?.Where(t => t.texture != null && t.name.StartsWith(layer, StringComparison.OrdinalIgnoreCase) &&
                                      // "Grass" must not take "GrassOnly_*"
                                      !all.Any(o => o.Length > layer.Length && o.StartsWith(layer, StringComparison.OrdinalIgnoreCase) && t.name.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
                .ToList() ?? new List<MatTexture>();

        /// <summary>URP terrain mask map: R metallic, G AO, B height, A smoothness. From RAOH (R rough, G AO, B height) or RHAO / ORM.</summary>
        static Texture2D MaskMap(Texture2D src, string srcName, string path)
        {
            if (src == null) return null;
            var file = AssetDatabase.GetAssetPath(src);
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            if (!ImageConversion.LoadImage(t, File.ReadAllBytes(file))) return null;
            var px = t.GetPixels32();
            string n = srcName.ToLowerInvariant();
            int rough = n.Contains("orm") || n.Contains("arm") ? 1 : 0;
            int ao = n.Contains("orm") || n.Contains("arm") ? 0 : n.Contains("rhao") ? 2 : 1;
            int height = n.Contains("rhao") ? 1 : n.Contains("raoh") ? 2 : -1;
            for (int i = 0; i < px.Length; i++)
            {
                var c = px[i];
                byte Ch(int k) => k == 0 ? c.r : k == 1 ? c.g : k == 2 ? c.b : c.a;
                px[i] = new Color32(0, Ch(ao), height >= 0 ? Ch(height) : (byte)128, (byte)(255 - Ch(rough)));
            }
            t.SetPixels32(px);
            File.WriteAllBytes(path, t.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(t);
            AssetDatabase.ImportAsset(path);
            if (AssetImporter.GetAtPath(path) is TextureImporter ti) { ti.sRGBTexture = false; ti.SaveAndReimport(); }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        /// <summary>Small sRGB texture of one colour (UE linear colour in), for layers painted with a flat colour.</summary>
        static Texture2D SolidTexture(Color linear, string path)
        {
            var c = (Color32)linear.gamma;
            c.a = 255;
            var t = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            t.SetPixels32(Enumerable.Repeat(c, 16).ToArray());
            File.WriteAllBytes(path, t.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(t);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        static bool Has(string s, params string[] keys)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var l = s.ToLowerInvariant();
            return keys.Any(l.Contains);
        }
    }
}
