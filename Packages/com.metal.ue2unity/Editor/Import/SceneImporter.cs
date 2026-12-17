using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// Rebuilds a UE level as a Unity scene: one prefab instance per mesh component (per instance
    /// for ISM/foliage) with material overrides, plus lights. Runs after meshes and materials.
    /// UE world space is cm, Z-up, left-handed; Unity is m, Y-up, left-handed. The mapping matches
    /// how meshes come in through FBX + bakeAxisConversion, and is checked per actor against the
    /// UE bounds center (reported when off by more than 5 cm).
    /// </summary>
    public static class SceneImporter
    {
        // Unity = (SX * ue.x, ue.z, SY * ue.y) / 100
        const int SX = 1, SY = -1;
        const float ToleranceM = 0.05f;

        public static Vector3 Pos(float[] v) => new Vector3(SX * v[0], v[2], SY * v[1]) * 0.01f;

        public static Quaternion Rot(float[] q)
        {
            // Rotation under an axis change M: vector part -> det(M) * M * v.
            float det = -SX * SY;
            return new Quaternion(det * SX * q[0], det * q[2], det * SY * q[1], q[3]);
        }

        public static Vector3 Scale(float[] s) => new Vector3(s[0], s[2], s[1]);

        public static void Import(string stagingDir, List<ManifestAsset> worlds, Dictionary<string, ManifestAsset> byPath,
            Dictionary<string, string> unityPathOf, string outRoot, ImportReport report)
        {
            foreach (var w in worlds)
            {
                var dst = $"{outRoot}/{w.uePath.Substring("/Game/".Length)}.unity";
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                // A scene that is open cannot be saved over from another scene, so rebuild it in place.
                var open = SceneManager.GetSceneByPath(dst);
                bool wasOpen = open.IsValid() && open.isLoaded;
                if (wasOpen) foreach (var g in open.GetRootGameObjects()) Object.DestroyImmediate(g);
                var scene = wasOpen ? open : EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                try
                {
                    int placed = 0, missing = 0, off = 0, cloths = 0;
                    float worst = 0;
                    var root = new GameObject(w.name);
                    SceneManager.MoveGameObjectToScene(root, scene);

                    foreach (var a in w.actors ?? new List<SceneActor>())
                    {
                        if (a.mesh == null || !unityPathOf.TryGetValue(a.mesh, out var meshPath)) { missing++; continue; }
                        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(meshPath);
                        if (prefab == null) { missing++; continue; }
                        var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                        go.name = a.name;
                        go.transform.SetParent(root.transform, false);
                        go.transform.SetPositionAndRotation(Pos(a.pos), Rot(a.rot));
                        go.transform.localScale = Scale(a.scale);
                        ApplyOverrides(go, a, byPath, unityPathOf);
                        if (go.GetComponentInChildren<Cloth>(true) != null) cloths++;
                        placed++;

                        if (a.boundsCenter is { Length: 3 })
                        {
                            var rs = go.GetComponentsInChildren<Renderer>();
                            if (rs.Length > 0)
                            {
                                var b = rs[0].bounds;
                                foreach (var r in rs.Skip(1)) b.Encapsulate(r.bounds);
                                var d = Vector3.Distance(b.center, Pos(a.boundsCenter));
                                worst = Mathf.Max(worst, d);
                                if (d > ToleranceM) off++;
                            }
                        }
                    }

                    AddPostProcess(root.transform);
                    AddPipelineOverride(root.transform, outRoot, report);
                    var prevActive = SceneManager.GetActiveScene();
                    SceneManager.SetActiveScene(scene);   // RenderSettings belong to the active scene
                    foreach (var land in w.landscapes ?? new List<SceneLandscape>())
                        TerrainImporter.Build(stagingDir, land, byPath, unityPathOf, dst.Substring(0, dst.Length - 6) + "_" + land.name, root.transform, report);
                    foreach (var l in w.lights ?? new List<SceneLight>()) AddLight(l, root.transform);
                    var env = w.environment;
                    if (w.lights?.Any(l => l.type == "Sky") == true || env?.atmosphere?.Present == true)
                        SetSky(dst.Substring(0, dst.Length - 6) + "_Sky.mat", env?.atmosphere);
                    if (env?.atmosphere?.Present == true) TintSunByAtmosphere(root.transform, w.lights, env.atmosphere);
                    SetFog(env?.fog, w.actors);
                    var probe = AddReflectionProbe(root.transform);
                    // Rendering only works once the import has finished, so meter afterwards.
                    if (pendingProfile != null && pendingProfile.TryGet<UnityEngine.Rendering.Universal.ColorAdjustments>(out var caPre)) caPre.postExposure.Override(0f);
                    if (probe != null) { var at = probe.transform.position; var name = w.name; var path = dst; MeterLater(path, at, name, 0, true); }
                    if (prevActive.IsValid() && prevActive != scene && prevActive.isLoaded) SceneManager.SetActiveScene(prevActive);
                    foreach (var tx in w.texts ?? new List<SceneText>()) AddText(tx, root.transform);

                    if (pendingProfile != null)
                    {
                        var pp = dst.Substring(0, dst.Length - 6) + "_PostProcess.asset";
                        AssetDatabase.DeleteAsset(pp);
                        AssetDatabase.CreateAsset(pendingProfile, pp);
                        foreach (var c in pendingProfile.components) AssetDatabase.AddObjectToAsset(c, pendingProfile);
                        pendingProfile = null;
                    }
                    EditorSceneManager.SaveScene(scene, dst);
                    report.Info($"{w.name}: {placed} objects, {w.lights?.Count ?? 0} lights" + (cloths > 0 ? $", {cloths} with Cloth" : "") +
                                (missing > 0 ? $", {missing} meshes missing" : "") +
                                $". Placement check: worst {worst * 100:F1} cm" + (off > 0 ? $", {off} off by > {ToleranceM * 100:F0} cm" : "") + ".");
                    if (wasOpen || exists(dst)) report.Updated++; else report.Created++;
                }
                finally
                {
                    if (!wasOpen) EditorSceneManager.CloseScene(scene, true);
                }
            }

            static bool exists(string p) => File.Exists(p);
        }

        /// <summary>UE overrides are per slot; Unity renderers list submesh materials, so swap by the slot's default material.</summary>
        static void ApplyOverrides(GameObject go, SceneActor a, Dictionary<string, ManifestAsset> byPath, Dictionary<string, string> unityPathOf)
        {
            if (a.materials == null || a.materials.All(string.IsNullOrEmpty)) return;
            if (!byPath.TryGetValue(a.mesh, out var meshAsset) || meshAsset.materials == null) return;

            var swap = new Dictionary<Material, Material>();
            for (int i = 0; i < a.materials.Count && i < meshAsset.materials.Count; i++)
            {
                var ov = a.materials[i];
                var def = meshAsset.materials[i].material;
                if (string.IsNullOrEmpty(ov) || def == null) continue;
                if (!unityPathOf.TryGetValue(def, out var dp) || !unityPathOf.TryGetValue(ov, out var op)) continue;
                var dm = AssetDatabase.LoadAssetAtPath<Material>(dp);
                var om = AssetDatabase.LoadAssetAtPath<Material>(op);
                if (dm != null && om != null) swap.TryAdd(dm, om);
            }
            // Submeshes follow UE slot order, so assign by index; that also covers slots whose default
            // material was never exported (engine materials such as WorldGridMaterial).
            foreach (var r in go.GetComponentsInChildren<Renderer>())
            {
                var mats = r.sharedMaterials;
                if (mats.Length == meshAsset.materials.Count)
                {
                    for (int i = 0; i < mats.Length && i < a.materials.Count; i++)
                        if (!string.IsNullOrEmpty(a.materials[i]) && unityPathOf.TryGetValue(a.materials[i], out var op) &&
                            AssetDatabase.LoadAssetAtPath<Material>(op) is { } om) mats[i] = om;
                }
                else mats = mats.Select(m => m != null && swap.TryGetValue(m, out var o) ? o : m).ToArray();
                r.sharedMaterials = mats;
            }
        }

        static void AddText(SceneText t, Transform parent)
        {
            var go = new GameObject("Text " + t.name);
            go.transform.SetParent(parent, false);
            go.transform.position = Pos(t.pos);
            // UE text faces its +X; a Unity TextMesh is read looking down +Z (front faces -Z).
            go.transform.rotation = Rot(t.rot) * Quaternion.FromToRotation(Vector3.back, new Vector3(SX, 0, 0));
            go.transform.localScale = Scale(t.scale);
            var tm = go.AddComponent<TextMesh>();
            tm.text = t.text;
            tm.fontSize = 64;
            tm.characterSize = t.size * 0.01f / (tm.fontSize * 0.1f);   // UE world size (cm) = glyph height
            tm.color = t.color is { Length: >= 3 } ? new Color(t.color[0], t.color[1], t.color[2]) : Color.white;
            tm.anchor = (t.align ?? "").Contains("CENTER") ? TextAnchor.LowerCenter : (t.align ?? "").Contains("RIGHT") ? TextAnchor.LowerRight : TextAnchor.LowerLeft;
            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            tm.font = font;
            go.GetComponent<MeshRenderer>().sharedMaterial = font.material;
        }

        /// <summary>UE renders with filmic (ACES-like) tonemapping by default; match it with a global URP Volume.</summary>
        static void AddPostProcess(Transform parent)
        {
            var go = new GameObject("PostProcess (UE filmic)");
            go.transform.SetParent(parent, false);
            var vol = go.AddComponent<UnityEngine.Rendering.Volume>();
            vol.isGlobal = true;
            var profile = ScriptableObject.CreateInstance<UnityEngine.Rendering.VolumeProfile>();
            var tm = profile.Add<UnityEngine.Rendering.Universal.Tonemapping>(true);
            tm.mode.Override(UnityEngine.Rendering.Universal.TonemappingMode.ACES);
            // URP's ACES is harsher than UE's filmic curve (UE fits ACES but with a softer toe/shoulder).
            // Matched by eye against UE on Paladin_overview.
            var ca = profile.Add<UnityEngine.Rendering.Universal.ColorAdjustments>(true);
            ca.contrast.Override(UeFilmicContrast);
            vol.sharedProfile = profile;
            pendingProfile = profile;
        }

        /// <summary>
        /// Converted levels render with their own copy of the project's URP asset (4 cascades, longer shadow
        /// distance, stronger SSAO, closer to UE's shadows and AO), swapped in only while the scene is loaded.
        /// The project's own pipeline assets are never modified.
        /// </summary>
        static void AddPipelineOverride(Transform root, string outRoot, ImportReport report)
        {
            var asset = EnsurePipelineAsset(outRoot, report);
            if (asset == null) return;
            var go = new GameObject("RenderQuality (UE2Unity)");
            go.transform.SetParent(root, false);
            go.AddComponent<UE2UnityPipelineOverride>().pipeline = asset;
        }

        static UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset EnsurePipelineAsset(string outRoot, ImportReport report)
        {
            const string Name = "UE2Unity_RPAsset";
            var dir = $"{outRoot}/Rendering";
            var path = $"{dir}/{Name}.asset";
            var existing = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset>(path);
            if (existing != null) return existing;   // user tweaks to it are kept

            var src = (UE2UnityPipelineOverride.Original ?? UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline)
                      as UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
            if (src == null) { report.Info("No URP asset in use; render quality override skipped."); return null; }
            Directory.CreateDirectory(dir);
            AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(src), path);
            var dst = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset>(path);

            // Own copy of the renderer too, so the SSAO change stays out of the project's renderer.
            var so = new SerializedObject(dst);
            var list = so.FindProperty("m_RendererDataList");
            for (int i = 0; i < list.arraySize; i++)
            {
                var rd = list.GetArrayElementAtIndex(i).objectReferenceValue;
                if (rd == null) continue;
                var rdPath = $"{dir}/{Name}_Renderer{(i == 0 ? "" : "_" + i)}.asset";
                AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(rd), rdPath);
                var copy = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.Universal.ScriptableRendererData>(rdPath);
                list.GetArrayElementAtIndex(i).objectReferenceValue = copy;
                foreach (var f in copy.rendererFeatures.Where(f => f != null && f.GetType().Name == "ScreenSpaceAmbientOcclusion"))
                {
                    var fo = new SerializedObject(f);
                    void SetF(string n, float v) { var p = fo.FindProperty("m_Settings." + n); if (p != null) p.floatValue = v; }
                    SetF("Intensity", 2.5f);
                    SetF("Radius", 0.8f);
                    SetF("DirectLightingStrength", 0.6f);
                    fo.ApplyModifiedPropertiesWithoutUndo();
                }
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            dst.shadowCascadeCount = 4;
            dst.shadowDistance = 60f;
            dst.cascade4Split = new Vector3(0.067f, 0.2f, 0.467f);   // ~4 m / 12 m / 28 m / 60 m
            EditorUtility.SetDirty(dst);
            AssetDatabase.SaveAssets();
            report.Info($"Created {path} (copy of {src.name}: 4 shadow cascades, 60 m, stronger SSAO), used only by converted levels.");
            return dst;
        }

        static UnityEngine.Rendering.VolumeProfile pendingProfile;
        const float UeFilmicContrast = -28f;
        // UE meters to ~18% grey and then applies its exposure compensation; calibrated against UE.
        const float ExposureBiasEv = 1f;

        /// <summary>UE metals reflect the level around them (Lumen / captured sky). Without a probe Unity
        /// reflects the bare skybox, whose dark lower half makes polished armor look black.</summary>
        static ReflectionProbe AddReflectionProbe(Transform root)
        {
            var rs = root.GetComponentsInChildren<Renderer>();
            if (rs.Length == 0) return null;
            var b = rs[0].bounds;
            foreach (var r in rs.Skip(1)) b.Encapsulate(r.bounds);
            var go = new GameObject("ReflectionProbe");
            go.transform.SetParent(root, false);
            // About eye height above whatever is under the level's centre (terrain or meshes). The lowest point of
            // the bounds can lie far below the ground in valley maps, and metering exposure there reads dark.
            float ground = b.min.y;
            Physics.SyncTransforms();
            if (Physics.Raycast(new Vector3(b.center.x, b.max.y + 10f, b.center.z), Vector3.down, out var hit, b.size.y + 20f))
                ground = hit.point.y;
            else foreach (var t in root.GetComponentsInChildren<Terrain>())
                ground = Mathf.Max(ground, t.SampleHeight(b.center) + t.transform.position.y);
            go.transform.position = new Vector3(b.center.x, ground + 1.6f, b.center.z);
            var p = go.AddComponent<ReflectionProbe>();
            p.mode = UnityEngine.Rendering.ReflectionProbeMode.Realtime;
            p.refreshMode = UnityEngine.Rendering.ReflectionProbeRefreshMode.OnAwake;
            p.size = b.size + Vector3.one;
            p.center = b.center - go.transform.position;
            p.boxProjection = true;
            p.resolution = 256;
            p.hdr = true;
            return p;
        }

        /// <summary>
        /// UE auto exposure (eye adaptation) brings the average scene luminance to ~18% grey; URP has none,
        /// so a UE level looks far darker. Render a 360° view without post-processing from the probe point,
        /// take the log-average luminance and bake the difference in as a fixed post exposure.
        /// </summary>
        /// <summary>Renders come out black until the editor has ticked a few frames after the import,
        /// so retry every half second for up to 30 s.</summary>
        static void MeterLater(string scenePath, Vector3 at, string level, int attempt = 0, bool defer = false)
        {
            if (defer)
            {
                double due = EditorApplication.timeSinceStartup + 0.5;
                void Tick()
                {
                    if (EditorApplication.timeSinceStartup < due) return;
                    EditorApplication.update -= Tick;
                    MeterLater(scenePath, at, level, attempt);
                }
                EditorApplication.update += Tick;
                return;
            }
            var sc = SceneManager.GetSceneByPath(scenePath);
            bool opened = !(sc.IsValid() && sc.isLoaded);
            if (opened) sc = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            try
            {
                var profile = sc.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<UnityEngine.Rendering.Volume>())
                    .Select(v => v.sharedProfile).FirstOrDefault(p => p != null);
                if (profile == null) return;
                var r = new ImportReport();
                if (!MatchAutoExposure(at, profile, r, level, attempt >= 60, out float avg))
                {
                    MeterLater(scenePath, at, level, attempt + 1, true);
                    return;
                }
                MatchFogBrightness(sc, avg, r, level);
                foreach (var (_, m) in r.Messages) Debug.Log("[UE2Unity] " + m);
                EditorUtility.SetDirty(profile);
                foreach (var c in profile.components) EditorUtility.SetDirty(c);
                AssetDatabase.SaveAssets();
            }
            finally { if (opened) EditorSceneManager.CloseScene(sc, true); }
        }

        /// <summary>
        /// Unity's fog colour is unlit (not scaled by the scene's lighting), so with the exposure boost a UE
        /// inscattering colour turns white. Keep its hue, set its brightness from the metered scene
        /// luminance (the horizon sits a bit above the scene average).
        /// </summary>
        static void MatchFogBrightness(Scene sc, float avg, ImportReport report, string level)
        {
            var prev = SceneManager.GetActiveScene();
            SceneManager.SetActiveScene(sc);
            try
            {
                if (!RenderSettings.fog) return;
                var c = RenderSettings.fogColor.linear;
                float m = Mathf.Max(c.r, c.g, c.b, 1e-4f);
                float target = Mathf.Clamp(avg * 2.5f, 0.02f, 1f);
                RenderSettings.fogColor = new Color(c.r / m * target, c.g / m * target, c.b / m * target).gamma;
                EditorSceneManager.MarkSceneDirty(sc);
                EditorSceneManager.SaveScene(sc);
                report.Info($"{level}: fog colour brightness set to {target:F2} (scene average {avg:F3}).");
            }
            finally { if (prev.IsValid() && prev != sc && prev.isLoaded) SceneManager.SetActiveScene(prev); }
        }

        static bool MatchAutoExposure(Vector3 at, UnityEngine.Rendering.VolumeProfile profile, ImportReport report, string level, bool last, out float avg)
        {
            const int Size = 128;
            avg = 0;
            bool asyncWas = ShaderUtil.allowAsyncCompilation;
            var go = new GameObject("UE2Unity_ExposureCam");   // no HideAndDontSave: URP skips hidden cameras
            var rt = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBHalf);
            var tex = new Texture2D(Size, Size, TextureFormat.RGBAHalf, false, true);
            try
            {
                // New materials compile asynchronously in the editor and draw nothing until then.
                ShaderUtil.allowAsyncCompilation = false;
                var cam = go.AddComponent<Camera>();
                cam.fieldOfView = 90; cam.aspect = 1; cam.nearClipPlane = 0.05f; cam.farClipPlane = 1000;
                cam.allowHDR = true; cam.targetTexture = rt;
                cam.transform.position = at;
                var lum = new List<float>(6 * Size * Size);
                foreach (var dir in new[] { Vector3.forward, Vector3.back, Vector3.left, Vector3.right, Vector3.down, Vector3.up })
                {
                    cam.transform.rotation = Quaternion.LookRotation(dir, dir == Vector3.up || dir == Vector3.down ? Vector3.forward : Vector3.up);
                    cam.Render();
                    RenderTexture.active = rt;
                    tex.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                    foreach (var c in tex.GetPixels()) lum.Add(0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b);
                }
                RenderTexture.active = null;
                // Like UE's histogram metering: drop the darkest and brightest 10%, log-average the rest.
                lum.Sort();
                int lo = lum.Count / 10, hi = lum.Count * 9 / 10;
                double sum = 0;
                for (int i = lo; i < hi; i++) sum += System.Math.Log(Mathf.Max(lum[i], 1e-4f));
                avg = (float)System.Math.Exp(sum / (hi - lo));
                if (avg < 2e-4f) { if (last) report.Info($"{level}: exposure probe rendered black; exposure left at 0 EV."); return last; }
                float ev = Mathf.Clamp(Mathf.Log(0.18f / avg, 2) + ExposureBiasEv, -4f, 6f);
                if (!profile.TryGet<UnityEngine.Rendering.Universal.ColorAdjustments>(out var ca)) ca = profile.Add<UnityEngine.Rendering.Universal.ColorAdjustments>(true);
                ca.postExposure.Override(ev);
                report.Info($"{level}: auto exposure matched (avg luminance {avg:F3} -> {ev:+0.0;-0.0} EV).");
                return true;
            }
            finally
            {
                ShaderUtil.allowAsyncCompilation = asyncWas;
                RenderTexture.active = null;
                Object.DestroyImmediate(go); Object.DestroyImmediate(tex); rt.Release(); Object.DestroyImmediate(rt);
            }
        }

        static readonly Vector3 UeDefaultRayleigh = new(0.175287f, 0.409607f, 1f);
        const float UeDefaultRayleighScale = 0.0331f;

        /// <summary>
        /// UE SkyAtmosphere has no URP counterpart. Unity's procedural sky is also a Rayleigh/Mie model, so
        /// drive it from the UE coefficients: tint from the Rayleigh colour relative to UE's default (Unity's
        /// 0.5 grey tint is the earth-like default), thickness from the scattering scale, ground from the albedo.
        /// Without an atmosphere (plain SkyLight) use a neutral sky with a light ground.
        /// </summary>
        static void SetSky(string path, SceneAtmosphere atm)
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(Shader.Find("Skybox/Procedural"));
                AssetDatabase.CreateAsset(mat, path);
            }
            if (atm != null && atm.Present)
            {
                var r = atm.rayleigh is { Length: 3 } ? new Vector3(atm.rayleigh[0], atm.rayleigh[1], atm.rayleigh[2]) : UeDefaultRayleigh;
                // Unity's tint shifts the scattering wavelengths: more tint in a channel = more of that colour.
                var tint = new Color(0.5f * r.x / UeDefaultRayleigh.x, 0.5f * r.y / UeDefaultRayleigh.y, 0.5f * r.z / UeDefaultRayleigh.z);
                float m = Mathf.Max(tint.r, tint.g, tint.b);
                if (m > 1) tint /= m;
                mat.SetColor("_SkyTint", tint);
                mat.SetFloat("_AtmosphereThickness", Mathf.Clamp(atm.rayleighScale / UeDefaultRayleighScale, 0.05f, 5f));
                var g = atm.groundAlbedo is { Length: 3 } ? new Color(atm.groundAlbedo[0], atm.groundAlbedo[1], atm.groundAlbedo[2]) : new Color(0.4f, 0.4f, 0.4f);
                // UE's ground albedo only bounces light into the atmosphere; Unity draws _GroundColor as a
                // visible lower hemisphere that also lights shadows from below. At full value it washes shadows out.
                mat.SetColor("_GroundColor", g * 0.45f);
                mat.SetFloat("_SunSize", 0.02f);
                mat.SetFloat("_Exposure", 1.3f);
            }
            else
            {
                mat.SetColor("_GroundColor", new Color(0.45f, 0.45f, 0.45f));
                mat.SetColor("_SkyTint", new Color(0.5f, 0.55f, 0.6f));
                mat.SetFloat("_AtmosphereThickness", 0.8f);
                mat.SetFloat("_Exposure", 1.1f);
            }
            EditorUtility.SetDirty(mat);
            RenderSettings.skybox = mat;
            RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Skybox;
            DynamicGI.UpdateEnvironment();
        }

        /// <summary>
        /// A UE "atmosphere sun light" is dimmed and reddened by the atmosphere it passes through (the light's
        /// intensity is the value above the atmosphere). Apply the same transmittance: optical depth of
        /// Rayleigh + Mie along the sun path, using the Kasten-Young air mass for the sun's elevation.
        /// </summary>
        static void TintSunByAtmosphere(Transform root, List<SceneLight> lights, SceneAtmosphere atm)
        {
            foreach (var light in root.GetComponentsInChildren<Light>())
            {
                if (light.type != LightType.Directional) continue;
                var src = lights?.FirstOrDefault(l => l.name == light.name);
                if (src != null && !src.atmosphereSun) continue;
                float elev = Mathf.Asin(Mathf.Clamp(-light.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                float zen = 90f - Mathf.Max(elev, 0f);
                float airMass = 1f / (Mathf.Cos(zen * Mathf.Deg2Rad) + 0.50572f * Mathf.Pow(Mathf.Max(96.07995f - zen, 0.01f), -1.6364f));
                var r = atm.rayleigh is { Length: 3 } ? new Vector3(atm.rayleigh[0], atm.rayleigh[1], atm.rayleigh[2]) : UeDefaultRayleigh;
                float mie = (atm.mieScale + atm.mieAbsorptionScale) * atm.mieHeightKm;
                Color t = Color.white;
                for (int c = 0; c < 3; c++)
                    t[c] = Mathf.Exp(-(atm.rayleighScale * r[c] * atm.rayleighHeightKm + mie) * airMass);
                light.color *= t;
            }
        }

        /// <summary>
        /// ExponentialHeightFog -> Unity linear distance fog. URP's built-in fog has no height falloff, and UE's fog is
        /// densest at the fog actor's height and thins above it, so a uniform exponential fog at that density buries
        /// levels whose content sits high above it. Take UE's density where the level's content is (median actor
        /// height + eye height), start at UE's start distance and end where UE's transmittance would drop to ~5%.
        /// </summary>
        static void SetFog(SceneFog fog, List<SceneActor> actors)
        {
            RenderSettings.fog = fog != null && fog.Present;
            if (!RenderSettings.fog) return;
            var zs = actors?.Where(a => a.pos is { Length: >= 3 }).Select(a => a.pos[2]).OrderBy(z => z).ToList();
            float refZ = (zs is { Count: > 0 } ? zs[zs.Count / 2] : 0f) + 170f;
            // UE's fog density is per 1000 world units (cm) at the fog height, i.e. per 10 m; it falls off as
            // exp(-falloff * dh / 1000 cm) above the fog actor.
            float dh = Mathf.Max(0f, refZ - fog.height);
            float perMetre = Mathf.Max(fog.density * Mathf.Exp(-fog.heightFalloff * dh / 1000f) / 10f, 1e-5f);
            float start = Mathf.Max(0f, fog.startDistance / 100f);
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogStartDistance = start;
            RenderSettings.fogEndDistance = start + 3f / perMetre;   // exp(-3) ~ 5% of the scene left visible
            RenderSettings.fogDensity = perMetre;                    // used if switched to Exponential by hand
            var c = fog.color is { Length: 3 } && fog.color.Max() > 0 ? new Color(fog.color[0], fog.color[1], fog.color[2]) : new Color(0.45f, 0.64f, 1f);
            float m = Mathf.Max(c.r, c.g, c.b);
            RenderSettings.fogColor = (m > 1 ? c / m : c).gamma;   // UE colours are linear
        }

        static void AddLight(SceneLight l, Transform parent)
        {
            if (l.type == "Sky")
            {
                RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Skybox;
                RenderSettings.ambientIntensity = Mathf.Clamp(l.intensity, 0f, 8f);
                return;
            }
            var go = new GameObject(l.name);
            go.transform.SetParent(parent, false);
            go.transform.position = Pos(l.pos);
            // UE lights shine along their +X; Unity lights along +Z.
            go.transform.rotation = Rot(l.rot) * Quaternion.FromToRotation(Vector3.forward, new Vector3(SX, 0, 0));
            var light = go.AddComponent<Light>();
            light.color = l.color is { Length: >= 3 } ? new Color(l.color[0], l.color[1], l.color[2]) : Color.white;
            light.shadows = LightShadows.Soft;
            switch (l.type)
            {
                case "Directional":
                    light.type = LightType.Directional;
                    // Per-light (scene-only) shadow settings; the project's URP asset is left alone.
                    var ld = go.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalLightData>() ?? go.AddComponent<UnityEngine.Rendering.Universal.UniversalAdditionalLightData>();
                    ld.softShadowQuality = UnityEngine.Rendering.Universal.SoftShadowQuality.High;
                    ld.usePipelineSettings = false;
                    light.shadowBias = 0.02f;         // pipeline default 0.05/0.35 detaches thin shadows (straps, fingers)
                    light.shadowNormalBias = 0.15f;
                    // UE lux used as-is: absolute brightness is set afterwards by the auto exposure match.
                    light.intensity = Mathf.Clamp(l.intensity, 0.05f, 100f);
                    break;
                case "Spot":
                    light.type = LightType.Spot;
                    light.spotAngle = Mathf.Clamp(l.angle, 1f, 179f);
                    goto case "Point";
                case "Point":
                    if (l.type == "Point") light.type = LightType.Point;
                    light.range = l.range * 0.01f;
                    light.intensity = Mathf.Clamp(l.intensity / 100f, 0.1f, 50f);   // UE candela/lumen -> Unity (approx.)
                    break;
                default:
                    light.type = LightType.Point;
                    light.range = 10f;
                    break;
            }
        }
    }
}
