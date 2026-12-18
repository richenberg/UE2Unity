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
            var weightNames = new List<string>();
            foreach (var l in land.layers)
            {
                var file = Path.Combine(stagingDir, l.file);
                if (!File.Exists(file)) continue;
                tl.Add(MakeLayer(l.name, land.layers.Select(x => x.name).ToList(), mat, byPath, unityPathOf, basePath, report));
                weights.Add(File.ReadAllBytes(file));
                weightNames.Add(l.name);
            }
            if (tl.Count > 0)
            {
                int wr = land.weightRes;
                data.alphamapResolution = wr;
                data.terrainLayers = tl.ToArray();
                // Layers the landscape graph fills procedurally ("AutoLandscape": grass on flat ground, rock on
                // slopes) end up without a texture. Hand their weight to the grass-like layer on flat ground and
                // to the rock-like layer on slopes, as UE's auto material does.
                var auto = Enumerable.Range(0, tl.Count).Where(k => tl[k].diffuseTexture == null).ToList();
                int flatK = PickLayer(tl, "grass", "moss", "meadow"), steepK = PickLayer(tl, "cliff", "rock", "stone");
                if (flatK < 0) flatK = Enumerable.Range(0, tl.Count).Where(k => !auto.Contains(k) && k != steepK).DefaultIfEmpty(-1).First();
                if (steepK < 0) steepK = flatK;
                bool redistribute = auto.Count > 0 && flatK >= 0;
                if (redistribute)
                    report.Info($"{land.name}: textureless layers ({string.Join(", ", auto.Select(k => tl[k].name))}) painted by slope: " +
                                $"{tl[flatK].name} below {AutoSlopeFrom}°, {tl[steepK].name} above {AutoSlopeTo}°.");

                var am = new float[wr, wr, tl.Count];
                for (int j = 0; j < wr; j++)
                for (int i = 0; i < wr; i++)
                {
                    float sum = 0;
                    for (int k = 0; k < tl.Count; k++) sum += weights[k][j * wr + i];
                    for (int k = 0; k < tl.Count; k++)
                        am[wr - 1 - j, i, k] = sum > 0 ? weights[k][j * wr + i] / sum : (k == 0 ? 1 : 0);
                    if (!redistribute) continue;
                    int row = wr - 1 - j;
                    float a = 0;
                    foreach (var k in auto) { a += am[row, i, k]; am[row, i, k] = 0; }
                    if (a <= 0) continue;
                    float steep = data.GetSteepness(i / (float)(wr - 1), row / (float)(wr - 1));
                    float s = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(AutoSlopeFrom, AutoSlopeTo, steep));
                    am[row, i, flatK] += a * (1 - s);
                    am[row, i, steepK] += a * s;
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
            if (land.grass is { Count: > 0 })
                ScatterGrass(land, data, terrain, weights, weightNames, unityPathOf, basePath, report);
            var colorMap = BakeColorMap(data, basePath + "_ColorMap.png");
            if (colorMap != null)
            {
                var tc = go.AddComponent<UE2UnityTerrainColor>();
                tc.colorMap = colorMap;
                tc.size = new Vector2(data.size.x, data.size.z);
            }
            report.Info($"{land.name}: terrain {data.size.x:F0}x{data.size.z:F0} m, {res}² heights ({lo / 100f:F1}..{hi / 100f:F1} m), {tl.Count} layers.");
        }

        /// <summary>Target size (m) of one detail cell: fine enough that sparse flowers and dense grass both work.</summary>
        const float GrassCellM = 0.5f;

        /// <summary>
        /// Landscape Grass Types -> Unity terrain details (instanced meshes). Each variety becomes a detail prototype;
        /// its density map is UE's: weight of the feeding paint layers (through the auto-slope mask and CheapContrast
        /// when the graph has them) x density (instances per 100 m2) x cell area, dithered to whole instances.
        /// </summary>
        static void ScatterGrass(SceneLandscape land, TerrainData data, Terrain terrain, List<byte[]> weights, List<string> names,
            Dictionary<string, string> unityPathOf, string basePath, ImportReport report)
        {
            int wr = land.weightRes;
            int res = Mathf.Clamp(Mathf.RoundToInt(data.size.x / GrassCellM / 32f) * 32, 32, 4032);
            data.SetDetailScatterMode(DetailScatterMode.InstanceCountMode);
            data.SetDetailResolution(res, 32);
            float cellArea = (data.size.x / res) * (data.size.z / res);
            var protos = new List<DetailPrototype>();
            var maps = new List<int[,]>();
            float maxCull = 0;
            int instances = 0;
            var dir = basePath + "_Grass";
            Directory.CreateDirectory(dir);

            foreach (var g in land.grass)
            {
                var idx = g.layers.Select(n => names.FindIndex(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase))).Where(k => k >= 0).ToList();
                if (idx.Count == 0) { report.Info($"{land.name}: grass {g.name}: its layers ({string.Join(", ", g.layers)}) were not exported."); continue; }
                // Weight of this grass type per detail cell (UE rows run along +Y, Unity rows along -Y).
                var w = new float[res, res];
                for (int r = 0; r < res; r++)
                for (int c = 0; c < res; c++)
                {
                    float u = (c + 0.5f) / res, v = (r + 0.5f) / res;
                    float x = u * wr - 0.5f, y = (1 - v) * wr - 0.5f;
                    int x0 = Mathf.Clamp((int)Mathf.Floor(x), 0, wr - 1), y0 = Mathf.Clamp((int)Mathf.Floor(y), 0, wr - 1);
                    int x1 = Mathf.Min(x0 + 1, wr - 1), y1 = Mathf.Min(y0 + 1, wr - 1);
                    float fx = Mathf.Clamp01(x - x0), fy = Mathf.Clamp01(y - y0);
                    float sum = 0;
                    foreach (var k in idx)
                    {
                        var b = weights[k];
                        float a0 = Mathf.Lerp(b[y0 * wr + x0], b[y0 * wr + x1], fx), a1 = Mathf.Lerp(b[y1 * wr + x0], b[y1 * wr + x1], fx);
                        sum += Mathf.Lerp(a0, a1, fy) / 255f;
                    }
                    if (g.autoSlope)
                    {
                        float steep = data.GetSteepness(u, v);
                        sum *= 1 - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(AutoSlopeFrom, AutoSlopeTo, steep));
                    }
                    if (g.contrast > 0) sum = Mathf.Lerp(-g.contrast, 1 + g.contrast, Mathf.Clamp01(sum));   // UE CheapContrast
                    w[r, c] = Mathf.Clamp01(sum);
                }

                foreach (var vty in g.varieties)
                {
                    var proto = GrassPrefab(vty.mesh, unityPathOf, dir);
                    if (proto == null) { report.Info($"{land.name}: grass mesh {vty.mesh} not imported, skipped."); continue; }
                    float perCell = vty.density / 100f * cellArea;
                    var map = new int[res, res];
                    uint seed = (uint)(protos.Count * 7919 + 17);
                    for (int r = 0; r < res; r++)
                    for (int c = 0; c < res; c++)
                    {
                        float n = w[r, c] * perCell;
                        if (n <= 0) continue;
                        int whole = (int)n;
                        float frac = n - whole;
                        if (frac > 0 && Hash01((uint)(r * 73856093) ^ (uint)(c * 19349663) ^ seed) < frac) whole++;
                        map[r, c] = Mathf.Min(whole, 255);
                        instances += map[r, c];
                    }
                    float[] sx = vty.scaleX is { Length: 2 } ? vty.scaleX : new[] { 1f, 1f };
                    float[] sz = vty.uniform ? sx : vty.scaleZ is { Length: 2 } ? vty.scaleZ : new[] { 1f, 1f };   // UE Z = Unity height
                    protos.Add(new DetailPrototype
                    {
                        usePrototypeMesh = true,
                        prototype = proto,
                        useInstancing = true,
                        renderMode = DetailRenderMode.VertexLit,
                        minWidth = sx[0], maxWidth = sx[1],
                        minHeight = sz[0], maxHeight = sz[1],
                        noiseSpread = 0.5f,
                        alignToGround = vty.alignToSurface ? 1f : 0f,
                        positionJitter = 1f,
                        healthyColor = Color.white, dryColor = Color.white,
                        useDensityScaling = true,
                    });
                    maps.Add(map);
                    maxCull = Mathf.Max(maxCull, vty.endCull / 100f);
                }
            }
            if (protos.Count == 0) return;
            data.detailPrototypes = protos.ToArray();
            for (int k = 0; k < maps.Count; k++) data.SetDetailLayer(0, 0, k, maps[k]);
            terrain.detailObjectDistance = Mathf.Clamp(maxCull > 0 ? maxCull : 100f, 20f, 250f);
            terrain.detailObjectDensity = 1f;
            EditorUtility.SetDirty(data);
            AssetDatabase.SaveAssets();
            report.Info($"{land.name}: landscape grass -> {protos.Count} detail meshes, {instances:N0} instances on a {res}² grid, drawn up to {terrain.detailObjectDistance:F0} m.");
        }

        /// <summary>
        /// Top-down colour of the terrain, the stand-in for UE's runtime virtual texture that plants sample to blend
        /// into the ground: each paint layer's average texture colour (times its tint) weighted by the final alphamaps.
        /// </summary>
        static Texture2D BakeColorMap(TerrainData data, string path)
        {
            var layers = data.terrainLayers;
            if (layers == null || layers.Length == 0) return null;
            var avg = new Color[layers.Length];
            for (int k = 0; k < layers.Length; k++)
            {
                var l = layers[k];
                Color c = new Color(0.5f, 0.5f, 0.5f);
                var tex = l != null ? l.diffuseTexture : null;
                var file = tex != null ? AssetDatabase.GetAssetPath(tex) : null;
                if (!string.IsNullOrEmpty(file) && File.Exists(file))
                {
                    var t = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
                    if (ImageConversion.LoadImage(t, File.ReadAllBytes(file)))
                    {
                        // Average in linear space on a coarse grid (the texture's mean is all a 3 m texel needs).
                        double r = 0, g = 0, b = 0; int n = 0;
                        int step = Mathf.Max(1, Mathf.Min(t.width, t.height) / 64);
                        for (int y = 0; y < t.height; y += step)
                        for (int x = 0; x < t.width; x += step)
                        {
                            var p = t.GetPixel(x, y).linear;
                            r += p.r; g += p.g; b += p.b; n++;
                        }
                        c = new Color((float)(r / n), (float)(g / n), (float)(b / n));
                    }
                    UnityEngine.Object.DestroyImmediate(t);
                }
                if (l != null) c *= (Color)(Vector4)l.diffuseRemapMax;
                avg[k] = c;
            }
            int w = data.alphamapWidth, h = data.alphamapHeight;
            var am = data.GetAlphamaps(0, 0, w, h);
            var px = new Color[w * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Color c = Color.black;
                for (int k = 0; k < layers.Length; k++) c += avg[k] * am[y, x, k];
                c.a = 1;
                px[y * w + x] = c.gamma;
            }
            var outTex = new Texture2D(w, h, TextureFormat.RGB24, false);
            outTex.SetPixels(px);
            File.WriteAllBytes(path, outTex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(outTex);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(path) is TextureImporter ti)
            {
                ti.wrapMode = TextureWrapMode.Clamp; ti.mipmapEnabled = false; ti.sRGBTexture = true;
                ti.textureCompression = TextureImporterCompression.Uncompressed;
                ti.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        static float Hash01(uint x)
        {
            x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16;
            return (x & 0xFFFFFF) / 16777216f;
        }

        /// <summary>Detail prototypes need a single mesh + renderer at the root: a small prefab of the model's LOD0, instancing on.</summary>
        static GameObject GrassPrefab(string uePath, Dictionary<string, string> unityPathOf, string dir)
        {
            if (uePath == null || !unityPathOf.TryGetValue(uePath, out var modelPath)) return null;
            var model = AssetDatabase.LoadAssetAtPath<GameObject>(modelPath);
            if (model == null) return null;
            var mf = model.GetComponentsInChildren<MeshFilter>(true).OrderBy(f => f.name.IndexOf("LOD0", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1)
                .ThenBy(f => f.name.IndexOf("LOD", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0).FirstOrDefault();
            var mr = mf != null ? mf.GetComponent<MeshRenderer>() : null;
            if (mf == null || mr == null) return null;
            foreach (var m in mr.sharedMaterials) if (m != null && !m.enableInstancing) { m.enableInstancing = true; EditorUtility.SetDirty(m); }
            var path = $"{dir}/{model.name}.prefab";
            var go = new GameObject(model.name);
            try
            {
                go.AddComponent<MeshFilter>().sharedMesh = mf.sharedMesh;
                go.AddComponent<MeshRenderer>().sharedMaterials = mr.sharedMaterials;
                return PrefabUtility.SaveAsPrefabAsset(go, path);
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        // Slope band (degrees) where a textureless "auto" layer turns from the grass layer into the rock layer.
        const float AutoSlopeFrom = 30f, AutoSlopeTo = 42f;

        /// <summary>First layer whose diffuse texture or layer name contains one of the keys; -1 if none.</summary>
        static int PickLayer(List<TerrainLayer> tl, params string[] keys)
        {
            for (int k = 0; k < tl.Count; k++)
                if (tl[k].diffuseTexture != null && (Has(tl[k].diffuseTexture.name, keys) || Has(tl[k].name, keys))) return k;
            return -1;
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
