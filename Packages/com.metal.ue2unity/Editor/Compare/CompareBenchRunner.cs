using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UE2Unity.Editor.Import;
using UE2Unity.Editor.Unreal;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UE2Unity.Editor.Compare
{
    /// <summary>Operations of the comparison bench (see <see cref="CompareBench"/>).</summary>
    public static class CompareBenchRunner
    {
        const string PackageRoot = "Packages/com.metal.ue2unity";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static string Root(CompareBench b) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", b.outputFolder));
        public static string UnrealDir(CompareBench b) => Path.Combine(Root(b), "unreal");
        public static string UnityDir(CompareBench b) => Path.Combine(Root(b), "unity");
        public static string GridDir(CompareBench b) => Path.Combine(Root(b), "grades");

        public static string FileName(BenchMap m, BenchShot s)
        {
            var n = m.Name + "_" + s.name;
            foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
            return n.Replace(' ', '_');
        }

        static IEnumerable<(BenchMap map, BenchShot shot)> Shots(CompareBench b, Func<BenchMap, bool> only = null) =>
            b.maps.Where(m => m.enabled && (only == null || only(m))).SelectMany(m => m.shots.Select(s => (m, s)));

        // ---------------------------------------------------------------- maps and cameras

        /// <summary>
        /// Adds every scene under a converter output folder (the one holding _ue2unity.json). The converter
        /// mirrors /Game there, so Assets/.../Unreal/A/B/Map.unity came from /Game/A/B/Map.
        /// </summary>
        public static int FillMaps(CompareBench b)
        {
            int added = 0;
            foreach (var state in Directory.GetFiles("Assets", "_ue2unity.json", SearchOption.AllDirectories))
            {
                var root = Path.GetDirectoryName(state).Replace('\\', '/');
                foreach (var scene in Directory.GetFiles(root, "*.unity", SearchOption.AllDirectories))
                {
                    var path = scene.Replace('\\', '/');
                    if (b.maps.Any(m => m.unityScene == path)) continue;
                    var rel = path.Substring(root.Length + 1);
                    b.maps.Add(new BenchMap { unrealMap = "/Game/" + rel.Substring(0, rel.Length - ".unity".Length), unityScene = path });
                    added++;
                }
            }
            b.maps.Sort((x, y) => string.CompareOrdinal(x.unityScene, y.unityScene));
            EditorUtility.SetDirty(b);
            return added;
        }

        /// <summary>Three cameras from what is in the scene: from above, at eye height and facing the sun.</summary>
        public static List<BenchShot> AutoShots()
        {
            var centers = Object.FindObjectsByType<Renderer>()
                .Where(r => r.enabled && r.gameObject.activeInHierarchy && !(r is ParticleSystemRenderer))
                .Select(r => r.bounds)
                .Where(bd => bd.size.magnitude > 0.2f && bd.size.magnitude < 300f)   // no sky domes, backdrops or terrains
                .Select(bd => bd.center).ToList();
            // With a terrain, keep what stands on it: stylized skies are made of many small cloud pieces high up.
            var terrains = Terrain.activeTerrains;
            if (terrains.Length > 0)
            {
                var onTerrain = centers.Where(c => terrains.Any(t =>
                {
                    var p = t.transform.position; var sz = t.terrainData.size;
                    return c.x >= p.x && c.x <= p.x + sz.x && c.z >= p.z && c.z <= p.z + sz.z && c.y <= p.y + sz.y + 50f;
                })).ToList();
                if (onTerrain.Count > 10) centers = onTerrain;
            }
            if (centers.Count == 0) centers.Add(Vector3.zero);
            float P(Func<Vector3, float> f, float q)
            {
                var v = centers.Select(f).OrderBy(x => x).ToList();
                return v[Mathf.Clamp((int)(q * (v.Count - 1)), 0, v.Count - 1)];
            }
            // The middle of the content, ignoring the outer 15% on each side (far-away props and backdrops).
            var min = new Vector3(P(c => c.x, .15f), 0, P(c => c.z, .15f));
            var max = new Vector3(P(c => c.x, .85f), 0, P(c => c.z, .85f));
            var target = new Vector3((min.x + max.x) / 2, P(c => c.y, .5f), (min.z + max.z) / 2);
            target.y = Ground(target, target.y);
            float r = Mathf.Clamp(Mathf.Max(max.x - min.x, max.z - min.z) / 2, 10f, 150f);

            var shots = new List<BenchShot>();
            var above = target + new Vector3(-0.6f, 0.55f, -0.6f).normalized * r * 1.6f;
            shots.Add(Shot("cima", above, target));

            var eyeFrom = target + new Vector3(-1, 0, -1).normalized * Mathf.Min(r * 0.5f, 25f);
            eyeFrom.y = Ground(eyeFrom, target.y) + 1.7f;
            shots.Add(Shot("perto", eyeFrom, new Vector3(target.x, eyeFrom.y - 1.2f, target.z)));

            var sun = Object.FindObjectsByType<Light>()
                .Where(l => l.type == LightType.Directional && l.isActiveAndEnabled)
                .OrderByDescending(l => l.intensity).FirstOrDefault();
            if (sun != null)
            {
                var toSun = -sun.transform.forward; toSun.y = 0;
                if (toSun.sqrMagnitude > 1e-4f)
                {
                    toSun.Normalize();
                    var from = target - toSun * r * 0.8f;
                    from.y = Ground(from, target.y) + Mathf.Max(3f, r * 0.15f);
                    shots.Add(Shot("contra_sol", from, from + toSun * 10f + Vector3.down * 0.9f));
                }
            }
            return shots;
        }

        static BenchShot Shot(string name, Vector3 from, Vector3 to) => new BenchShot
        {
            name = name, position = Round(from),
            rotation = Round(Quaternion.LookRotation(to - from, Vector3.up).eulerAngles),
        };

        static Vector3 Round(Vector3 v) => new(Mathf.Round(v.x * 100) / 100, Mathf.Round(v.y * 100) / 100, Mathf.Round(v.z * 100) / 100);

        static float Ground(Vector3 at, float fallback)
        {
            foreach (var t in Terrain.activeTerrains)
            {
                var p = t.transform.position; var s = t.terrainData.size;
                if (at.x >= p.x && at.x <= p.x + s.x && at.z >= p.z && at.z <= p.z + s.z) return t.SampleHeight(at) + p.y;
            }
            // No terrain: the highest surface not far above the content (skips sky pieces with colliders).
            Physics.SyncTransforms();
            var hits = Physics.RaycastAll(new Vector3(at.x, fallback + 200f, at.z), Vector3.down, 2000f);
            return hits.Length > 0 ? hits.Max(h => h.point.y) : fallback;
        }

        // ---------------------------------------------------------------- Unreal reference photos

        [Serializable] class UeShot { public string map, name, file; public float[] pos, forward, up; public float hfov; }
        [Serializable] class UeShots { public int width, height, minFrames; public float warmupSeconds; public List<UeShot> shots = new(); }

        public static bool UnrealBusy { get; private set; }

        /// <summary>Writes unreal/shots.json (cameras converted to UE space) for Tools~/ue/capture.py.</summary>
        public static string WriteUnrealShots(CompareBench b, out int count, Func<BenchMap, bool> only = null)
        {
            var dir = UnrealDir(b);
            Directory.CreateDirectory(dir);
            var cfg = new UeShots { width = b.width, height = b.height, minFrames = b.unrealMinFrames, warmupSeconds = b.unrealWarmupSeconds };
            foreach (var (m, sh) in Shots(b, only))
            {
                var rot = Quaternion.Euler(sh.rotation);
                cfg.shots.Add(new UeShot
                {
                    map = m.unrealMap, name = sh.name, file = FileName(m, sh), hfov = b.horizontalFov,
                    pos = SceneImporter.ToUePos(sh.position),
                    forward = SceneImporter.ToUeDir(rot * Vector3.forward),
                    up = SceneImporter.ToUeDir(rot * Vector3.up),
                });
            }
            var shotsPath = Path.Combine(dir, "shots.json");
            File.WriteAllText(shotsPath, JsonUtility.ToJson(cfg, true));
            count = cfg.shots.Count;
            return shotsPath;
        }

        /// <summary>Opens Unreal offscreen and photographs every enabled shot (Tools~/ue/capture.py).</summary>
        public static async Task<bool> PhotographUnreal(CompareBench b, Action<string> progress = null)
        {
            var s = Settings.UE2UnitySettings.instance;
            var uproject = s.uprojectPath;
            var engine = string.IsNullOrEmpty(uproject) ? null : UnrealLocator.FindEngineRoot(uproject, s.engineRootOverride);
            if (engine == null) { Debug.LogError("[Bancada] Projeto da Unreal não configurado (janela do UE2Unity)."); return false; }

            var shotsPath = WriteUnrealShots(b, out var count);
            if (count == 0) { Debug.LogWarning("[Bancada] Nenhuma câmera nos mapas ligados."); return false; }
            var dir = UnrealDir(b);

            UnrealBusy = true;
            try
            {
                var proc = new UnrealProcess();
                proc.Log += (l, msg) =>
                {
                    progress?.Invoke(msg);
                    if (l == LogLevel.Error) Debug.LogError("[Bancada] " + msg); else Debug.Log("[Bancada] " + msg);
                };
                var script = Path.GetFullPath(PackageRoot + "/Tools~/ue/capture.py");
                await proc.RunEditorPythonAsync(engine, uproject, script,
                    new Dictionary<string, string> { ["UE2UNITY_IN"] = shotsPath, ["UE2UNITY_OUT"] = dir },
                    Path.Combine(dir, "capture.log"), default, keepTicking: true);
            }
            finally { UnrealBusy = false; }
            int ok = Shots(b).Count(x => File.Exists(Path.Combine(dir, FileName(x.map, x.shot) + ".png")));
            Debug.Log($"[Bancada] Unreal: {ok}/{count} fotos em {dir}");
            return ok == count;
        }

        // ---------------------------------------------------------------- Unity photos

        /// <summary>Opens each enabled scene, photographs its shots, then restores the scenes that were open.</summary>
        public static int PhotographUnity(CompareBench b, bool askToSave = true, Func<BenchMap, bool> only = null)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                if (!SceneManager.GetSceneAt(i).isDirty) continue;
                if (!askToSave) throw new InvalidOperationException("Há cenas abertas com mudanças não salvas.");
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return 0;
                break;
            }
            var dir = UnityDir(b);
            Directory.CreateDirectory(dir);
            var setup = EditorSceneManager.GetSceneManagerSetup();
            bool asyncWas = ShaderUtil.allowAsyncCompilation;
            int n = 0;
            try
            {
                ShaderUtil.allowAsyncCompilation = false;   // new materials would draw nothing until compiled
                var maps = b.maps.Where(m => m.enabled && m.shots.Count > 0 && (only == null || only(m))).ToList();
                for (int mi = 0; mi < maps.Count; mi++)
                {
                    var m = maps[mi];
                    if (!File.Exists(m.unityScene)) { Debug.LogWarning("[Bancada] Cena não encontrada: " + m.unityScene); continue; }
                    EditorUtility.DisplayProgressBar("Bancada", "Unity: " + m.Name, (float)mi / maps.Count);
                    EditorSceneManager.OpenScene(m.unityScene, OpenSceneMode.Single);
                    foreach (var sh in m.shots)
                    {
                        RenderShot(b, sh, Path.Combine(dir, FileName(m, sh) + ".png"));
                        n++;
                    }
                }
            }
            finally
            {
                ShaderUtil.allowAsyncCompilation = asyncWas;
                EditorUtility.ClearProgressBar();
                if (setup.Length > 0) EditorSceneManager.RestoreSceneManagerSetup(setup);
            }
            Debug.Log($"[Bancada] Unity: {n} fotos em {dir}");
            return n;
        }

        public static void RenderShot(CompareBench b, BenchShot sh, string path)
        {
            var src = RenderLinear(b, sh);
            var outTex = new Texture2D(b.width, b.height, TextureFormat.RGB24, false);
            var dst = new Color32[src.Length];
            for (int i = 0; i < src.Length; i++)
            {
                var c = src[i];   // linear, already tonemapped by the camera's post-processing
                dst[i] = new Color(Mathf.Clamp01(c.r), Mathf.Clamp01(c.g), Mathf.Clamp01(c.b)).gamma;
            }
            outTex.SetPixels32(dst);
            File.WriteAllBytes(path, outTex.EncodeToPNG());
            Object.DestroyImmediate(outTex);
        }

        /// <summary>The shot as display-linear pixels (after the scene's post-processing and tonemapping).</summary>
        public static Color[] RenderLinear(CompareBench b, BenchShot sh)
        {
            int w = b.width, h = b.height;
            var go = new GameObject("UE2Unity_BenchCam");   // not hidden: URP skips hidden cameras
            var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf);   // HDR: 8 bits would clip before exposure
            var tex = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
            try
            {
                go.transform.SetPositionAndRotation(sh.position, Quaternion.Euler(sh.rotation));
                var cam = go.AddComponent<Camera>();
                cam.fieldOfView = Camera.HorizontalToVerticalFieldOfView(b.horizontalFov, (float)w / h);
                cam.aspect = (float)w / h;
                cam.nearClipPlane = 0.05f; cam.farClipPlane = b.unityFarClip;
                cam.allowHDR = true; cam.targetTexture = rt;
                var data = go.AddComponent<UniversalAdditionalCameraData>();
                data.renderPostProcessing = true;
                data.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                data.antialiasingQuality = AntialiasingQuality.High;
                for (int i = 0; i < Mathf.Max(1, b.unityWarmupRenders); i++) cam.Render();
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                RenderTexture.active = null;
                return tex.GetPixels();
            }
            finally
            {
                RenderTexture.active = null;
                Object.DestroyImmediate(go); Object.DestroyImmediate(tex); rt.Release(); Object.DestroyImmediate(rt);
            }
        }

        // ---------------------------------------------------------------- calibration from the reference

        /// <summary>
        /// Light units do not carry over (UE lux + auto exposure vs a fixed Unity exposure), so each map gets the
        /// exposure that makes its shots as bright as the Unreal photos: Color Adjustments > Post Exposure of the
        /// scene's global volume, a few passes because tonemapping is not linear. Metering like UE's histogram
        /// (log average without the darkest and brightest 10%). Returns one line per map.
        /// </summary>
        public static List<string> CalibrateExposure(CompareBench b, Func<BenchMap, bool> only = null, int passes = 4)
        {
            var log = new List<string>();
            var maps = b.maps.Where(m => m.enabled && m.shots.Count > 0 && (only == null || only(m)) && File.Exists(m.unityScene)).ToList();
            // Metered up front: opening a scene unloads textures nothing references.
            var refs = maps.ToDictionary(m => m, m => m.shots.Select(s =>
            {
                var t = Load(Path.Combine(UnrealDir(b), FileName(m, s) + ".png"));
                if (t == null) return (s, lum: -1.0);
                var lum = Meter(t.GetPixels(), true);
                Object.DestroyImmediate(t);
                return (s, lum);
            }).Where(x => x.lum > 0).ToList());
            bool asyncWas = ShaderUtil.allowAsyncCompilation;
            try
            {
                ShaderUtil.allowAsyncCompilation = false;
                foreach (var m in maps)
                {
                    if (refs[m].Count == 0) { log.Add($"{m.Name}: sem fotos da Unreal"); continue; }
                    var scene = EditorSceneManager.OpenScene(m.unityScene, OpenSceneMode.Single);
                    var vol = Object.FindObjectsByType<UnityEngine.Rendering.Volume>()
                        .Where(v => v.isGlobal && v.sharedProfile != null).OrderByDescending(v => v.priority).FirstOrDefault();
                    if (vol == null) { log.Add($"{m.Name}: sem volume global"); continue; }
                    var prof = vol.sharedProfile;
                    if (!prof.TryGet<ColorAdjustments>(out var ca)) ca = prof.Add<ColorAdjustments>(true);
                    ca.postExposure.overrideState = true;
                    float start = ca.postExposure.value;
                    for (int pass = 0; pass < passes; pass++)
                    {
                        double sum = 0;
                        for (int i = 0; i < refs[m].Count; i++)
                            sum += Math.Log(refs[m][i].lum / Math.Max(Meter(RenderLinear(b, refs[m][i].s), false), 1e-4), 2);
                        float delta = Mathf.Clamp((float)(sum / refs[m].Count), -3f, 3f);
                        ca.postExposure.value += delta;
                        if (Mathf.Abs(delta) < 0.05f) break;
                    }
                    EditorUtility.SetDirty(prof);
                    AssetDatabase.SaveAssetIfDirty(prof);
                    log.Add($"{m.Name}: exposição {start:+0.00;-0.00} -> {ca.postExposure.value:+0.00;-0.00} EV");
                }
            }
            finally
            {
                ShaderUtil.allowAsyncCompilation = asyncWas;
            }
            foreach (var l in log) Debug.Log("[Bancada] " + l);
            return log;
        }

        static readonly string[] SkyTintProps = { "_SkyTint", "_OverallColor", "_SkyColor", "_Tint", "_Color" };

        /// <summary>
        /// Sky colour and brightness from the reference: the sky pixels (found by a second render with no skybox,
        /// a magenta background and the volumes off) of the Unity shots are matched to the same pixels of the
        /// Unreal photos by scaling the skybox's exposure and tint. Run after <see cref="CalibrateExposure"/>.
        /// </summary>
        public static List<string> CalibrateSky(CompareBench b, Func<BenchMap, bool> only = null, int passes = 3)
        {
            var log = new List<string>();
            var maps = b.maps.Where(m => m.enabled && m.shots.Count > 0 && (only == null || only(m)) && File.Exists(m.unityScene)).ToList();
            var refs = maps.ToDictionary(m => m, m => m.shots.Select(s =>
            {
                var t = Load(Path.Combine(UnrealDir(b), FileName(m, s) + ".png"));
                if (t == null) return (s, px: (Color[])null);
                var px = t.GetPixels();
                Object.DestroyImmediate(t);
                return (s, px);
            }).Where(x => x.px != null && x.px.Length == b.width * b.height).ToList());
            bool asyncWas = ShaderUtil.allowAsyncCompilation;
            try
            {
                ShaderUtil.allowAsyncCompilation = false;
                foreach (var m in maps)
                {
                    EditorSceneManager.OpenScene(m.unityScene, OpenSceneMode.Single);
                    var sky = RenderSettings.skybox;
                    if (sky == null || refs[m].Count == 0) { log.Add($"{m.Name}: sem céu ou sem fotos"); continue; }
                    var tintProp = SkyTintProps.FirstOrDefault(sky.HasColor);
                    bool hasExp = sky.HasFloat("_Exposure");
                    var masks = refs[m].Select(x => SkyMask(b, x.s)).ToList();
                    string before = Describe(sky, tintProp, hasExp);
                    for (int pass = 0; pass < passes; pass++)
                    {
                        var ue = Vector3.zero; var un = Vector3.zero; int n = 0;
                        for (int i = 0; i < refs[m].Count; i++)
                        {
                            var mask = masks[i];
                            if (mask.Count(x => x) < mask.Length / 50) continue;   // under 2% sky: nothing to learn
                            var u = RenderLinear(b, refs[m][i].s);
                            var r = refs[m][i].px;
                            for (int p = 0; p < mask.Length; p++)
                            {
                                if (!mask[p]) continue;
                                var c = r[p].linear;
                                ue += new Vector3(c.r, c.g, c.b);
                                un += new Vector3(u[p].r, u[p].g, u[p].b);
                                n++;
                            }
                        }
                        if (n == 0) break;
                        float L(Vector3 v) => 0.2126f * v.x + 0.7152f * v.y + 0.0722f * v.z;
                        float lum = Mathf.Clamp(L(ue) / Mathf.Max(L(un), 1e-4f), 0.25f, 4f);
                        var chan = new Vector3(ue.x / Mathf.Max(un.x, 1e-4f), ue.y / Mathf.Max(un.y, 1e-4f), ue.z / Mathf.Max(un.z, 1e-4f)) / Mathf.Max(L(ue) / Mathf.Max(L(un), 1e-4f), 1e-4f);
                        if (hasExp) sky.SetFloat("_Exposure", sky.GetFloat("_Exposure") * lum);
                        if (tintProp != null)
                        {
                            var t = sky.GetColor(tintProp);
                            // Procedural tint is a scattering weight in 0..1 and reacts strongly: half steps.
                            var k = hasExp ? new Vector3(Mathf.Sqrt(chan.x), Mathf.Sqrt(chan.y), Mathf.Sqrt(chan.z)) : chan * (hasExp ? 1f : lum);
                            t = new Color(t.r * Mathf.Clamp(k.x, 0.5f, 2f), t.g * Mathf.Clamp(k.y, 0.5f, 2f), t.b * Mathf.Clamp(k.z, 0.5f, 2f), t.a);
                            if (tintProp == "_SkyTint") { float mx = Mathf.Max(t.r, t.g, t.b); if (mx > 1) t /= mx; }
                            sky.SetColor(tintProp, t);
                        }
                        if (Mathf.Abs(Mathf.Log(lum, 2)) < 0.07f && Mathf.Abs(chan.x - 1) < 0.05f && Mathf.Abs(chan.z - 1) < 0.05f) break;
                    }
                    EditorUtility.SetDirty(sky);
                    AssetDatabase.SaveAssetIfDirty(sky);
                    DynamicGI.UpdateEnvironment();
                    log.Add($"{m.Name}: céu {before} -> {Describe(sky, tintProp, hasExp)}");
                }
            }
            finally { ShaderUtil.allowAsyncCompilation = asyncWas; }
            foreach (var l in log) Debug.Log("[Bancada] " + l);
            return log;
        }

        static string Describe(Material sky, string tintProp, bool hasExp) =>
            (hasExp ? $"exposição {sky.GetFloat("_Exposure"):0.00} " : "") + (tintProp != null ? $"{tintProp} #{ColorUtility.ToHtmlStringRGB(sky.GetColor(tintProp))}" : "");

        /// <summary>True where the shot sees only sky: render with no skybox over magenta, volumes and fog off.</summary>
        static bool[] SkyMask(CompareBench b, BenchShot sh)
        {
            var sky = RenderSettings.skybox; bool fog = RenderSettings.fog;
            var vols = Object.FindObjectsByType<UnityEngine.Rendering.Volume>().Select(v => (v, w: v.weight)).ToList();
            int w = b.width, h = b.height;
            var go = new GameObject("UE2Unity_BenchSkyMask");
            var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            try
            {
                RenderSettings.skybox = null; RenderSettings.fog = false;
                foreach (var (v, _) in vols) v.weight = 0f;
                go.transform.SetPositionAndRotation(sh.position, Quaternion.Euler(sh.rotation));
                var cam = go.AddComponent<Camera>();
                cam.fieldOfView = Camera.HorizontalToVerticalFieldOfView(b.horizontalFov, (float)w / h);
                cam.aspect = (float)w / h;
                cam.nearClipPlane = 0.05f; cam.farClipPlane = b.unityFarClip;
                cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.magenta;
                cam.targetTexture = rt;
                var data = go.AddComponent<UniversalAdditionalCameraData>();
                data.renderPostProcessing = false;
                cam.Render();
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                RenderTexture.active = null;
                var px = tex.GetPixels32();
                var mask = new bool[px.Length];
                for (int i = 0; i < px.Length; i++) mask[i] = px[i].r > 240 && px[i].g < 15 && px[i].b > 240;
                return mask;
            }
            finally
            {
                RenderSettings.skybox = sky; RenderSettings.fog = fog;
                foreach (var (v, wt) in vols) v.weight = wt;
                RenderTexture.active = null;
                Object.DestroyImmediate(go); Object.DestroyImmediate(tex); rt.Release(); Object.DestroyImmediate(rt);
            }
        }

        /// <summary>Log-average luminance without the darkest and brightest 10% (display-linear).</summary>
        static double Meter(Color[] px, bool srgb)
        {
            var lum = new List<float>(px.Length / 4 + 1);
            for (int i = 0; i < px.Length; i += 4)   // every 4th pixel is plenty
            {
                var c = px[i];
                if (srgb) c = c.linear;
                lum.Add(0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b);
            }
            lum.Sort();
            int lo = lum.Count / 10, hi = lum.Count * 9 / 10;
            double s = 0;
            for (int i = lo; i < hi; i++) s += Math.Log(Math.Max(lum[i], 1e-4));
            return Math.Exp(s / Math.Max(1, hi - lo));
        }

        // ---------------------------------------------------------------- side by side + report

        public sealed class ShotResult
        {
            public string map, shot;
            public float lumUnreal, lumUnity, diff;
            public Color avgUnreal, avgUnity;
        }

        /// <summary>Unreal | Unity per shot in grades/, relatorio.csv, and one line per run in historico.csv.</summary>
        public static List<ShotResult> BuildGrids(CompareBench b, string runLabel = "")
        {
            var res = new List<ShotResult>();
            Directory.CreateDirectory(GridDir(b));
            foreach (var (m, sh) in Shots(b))
            {
                var f = FileName(m, sh) + ".png";
                var ue = Load(Path.Combine(UnrealDir(b), f));
                var un = Load(Path.Combine(UnityDir(b), f));
                if (ue == null || un == null)
                {
                    Debug.LogWarning($"[Bancada] Falta foto {(ue == null ? "da Unreal" : "da Unity")}: {f}");
                    if (ue) Object.DestroyImmediate(ue); if (un) Object.DestroyImmediate(un);
                    continue;
                }
                int w = Mathf.Min(ue.width, un.width), h = Mathf.Min(ue.height, un.height);
                var a = ue.GetPixels32(); var c = un.GetPixels32();
                var grid = new Texture2D(w * 2, h, TextureFormat.RGB24, false);
                var g = new Color32[w * 2 * h];
                double la = 0, lc = 0, d = 0; var sa = Vector3.zero; var sc = Vector3.zero;
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var pa = a[y * ue.width + x]; var pc = c[y * un.width + x];
                    g[y * w * 2 + x] = pa; g[y * w * 2 + w + x] = pc;
                    la += Lum(pa); lc += Lum(pc);
                    d += (Math.Abs(pa.r - pc.r) + Math.Abs(pa.g - pc.g) + Math.Abs(pa.b - pc.b)) / 3.0;
                    sa += new Vector3(pa.r, pa.g, pa.b); sc += new Vector3(pc.r, pc.g, pc.b);
                }
                grid.SetPixels32(g);
                File.WriteAllBytes(Path.Combine(GridDir(b), FileName(m, sh) + ".jpg"), grid.EncodeToJPG(90));
                int n = w * h;
                res.Add(new ShotResult
                {
                    map = m.Name, shot = sh.name,
                    lumUnreal = (float)(la / n), lumUnity = (float)(lc / n), diff = (float)(d / n),
                    avgUnreal = Avg(sa / n), avgUnity = Avg(sc / n),
                });
                Object.DestroyImmediate(grid); Object.DestroyImmediate(ue); Object.DestroyImmediate(un);
            }
            WriteReport(b, res, runLabel);
            return res;
        }

        // ---------------------------------------------------------------- pairs for the web page

        public static string PairsDir(CompareBench b) => Path.Combine(Root(b), "pagina");

        // note is written by hand in pairs.json, to say what the shot shows. The bench leaves it empty.
        [Serializable] class WebPair { public string name, map, shot, note, unreal, unity; public int width, height; public float diff; }
        [Serializable] class WebPairs { public string generated; public List<WebPair> pairs = new(); }

        /// <summary>
        /// Writes pagina/: both photos of every shot as JPEG plus pairs.json, which docs/compare.html
        /// turns into one slider per shot. Both frames come from the same camera, so they wipe exactly.
        /// </summary>
        public static int ExportPairs(CompareBench b, List<ShotResult> results = null)
        {
            var dir = PairsDir(b);
            Directory.CreateDirectory(dir);
            var all = new WebPairs { generated = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };

            foreach (var (m, sh) in Shots(b))
            {
                var f = FileName(m, sh);
                var ue = Load(Path.Combine(UnrealDir(b), f + ".png"));
                var un = Load(Path.Combine(UnityDir(b), f + ".png"));
                if (ue == null || un == null)
                {
                    Debug.LogWarning($"[Bancada] Sem par para {f}: falta a foto {(ue == null ? "da Unreal" : "da Unity")}.");
                    if (ue) Object.DestroyImmediate(ue); if (un) Object.DestroyImmediate(un);
                    continue;
                }
                // The page lays one over the other, so a pair of different sizes would not line up.
                if (ue.width != un.width || ue.height != un.height)
                    Debug.LogWarning($"[Bancada] {f}: Unreal {ue.width}x{ue.height} e Unity {un.width}x{un.height} " +
                                     "têm tamanhos diferentes; refotografe os dois lados com a mesma bancada.");

                File.WriteAllBytes(Path.Combine(dir, f + "-unreal.jpg"), ue.EncodeToJPG(92));
                File.WriteAllBytes(Path.Combine(dir, f + "-unity.jpg"), un.EncodeToJPG(92));
                var r = results?.FirstOrDefault(x => x.map == m.Name && x.shot == sh.name);
                all.pairs.Add(new WebPair
                {
                    name = m.Name + " · " + sh.name, map = m.Name, shot = sh.name, note = "",
                    unreal = f + "-unreal.jpg", unity = f + "-unity.jpg",
                    width = ue.width, height = ue.height, diff = r?.diff ?? -1f,
                });
                Object.DestroyImmediate(ue); Object.DestroyImmediate(un);
            }

            File.WriteAllText(Path.Combine(dir, "pairs.json"), JsonUtility.ToJson(all, true), Encoding.UTF8);
            return all.pairs.Count;
        }

        static Color Avg(Vector3 v) => new(v.x / 255f, v.y / 255f, v.z / 255f);

        static void WriteReport(CompareBench b, List<ShotResult> res, string runLabel)
        {
            var sb = new StringBuilder("mapa;camera;brilho_unreal;brilho_unity;unity/unreal;diferenca_media_0a255;cor_media_unreal;cor_media_unity\n");
            foreach (var r in res)
                sb.Append(string.Join(";", r.map, r.shot, F(r.lumUnreal), F(r.lumUnity),
                    F(r.lumUnreal > 1e-4f ? r.lumUnity / r.lumUnreal : 0), F(r.diff),
                    "#" + ColorUtility.ToHtmlStringRGB(r.avgUnreal), "#" + ColorUtility.ToHtmlStringRGB(r.avgUnity))).Append('\n');
            File.WriteAllText(Path.Combine(Root(b), "relatorio.csv"), sb.ToString(), Encoding.UTF8);

            // History: one column per map, so a converter change can be judged at a glance (lower = closer to Unreal).
            var hist = Path.Combine(Root(b), "historico.csv");
            var maps = b.maps.Select(m => m.Name).ToList();
            if (!File.Exists(hist)) File.WriteAllText(hist, "data;rodada;media;" + string.Join(";", maps) + "\n", Encoding.UTF8);
            var line = new List<string> { DateTime.Now.ToString("yyyy-MM-dd HH:mm"), runLabel?.Replace(';', ','),
                F(res.Count > 0 ? res.Average(r => r.diff) : 0) };
            foreach (var m in maps)
            {
                var rs = res.Where(r => r.map == m).ToList();
                line.Add(rs.Count > 0 ? F(rs.Average(r => r.diff)) : "");
            }
            File.AppendAllText(hist, string.Join(";", line) + "\n", Encoding.UTF8);
        }

        static string F(float v) => v.ToString("0.000", Inv);

        static double Lum(Color32 c) => 0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b;

        static Texture2D Load(string path)
        {
            if (!File.Exists(path)) return null;
            var t = new Texture2D(2, 2, TextureFormat.RGB24, false);
            return t.LoadImage(File.ReadAllBytes(path)) ? t : null;
        }
    }
}
