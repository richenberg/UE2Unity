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

        /// <summary>Inverse of <see cref="Pos"/>: Unity metres -> UE cm.</summary>
        public static float[] ToUePos(Vector3 u) => new[] { u.x * 100f / SX, u.z * 100f / SY, u.y * 100f };
        /// <summary>Direction (no scale) Unity -> UE axes.</summary>
        public static float[] ToUeDir(Vector3 u) => new[] { u.x / SX, u.z / SY, u.y };

        /// <summary>Cascade components -> instances of the prefabs ParticleImporter made, under one "Particles" group.</summary>
        static int AddParticles(List<SceneParticle> list, Transform root, Dictionary<string, string> unityPathOf)
        {
            if (list == null || list.Count == 0) return 0;
            var group = new GameObject("Particles").transform;
            group.SetParent(root, false);
            int n = 0;
            foreach (var p in list)
            {
                if (!unityPathOf.TryGetValue(p.template ?? "", out var path) || !path.EndsWith(".prefab")) continue;
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) continue;
                var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, root.gameObject.scene);
                go.name = p.name;
                go.transform.SetParent(group, false);
                go.transform.SetPositionAndRotation(Pos(p.pos), Rot(p.rot));
                go.transform.localScale = Scale(p.scale);
                if (!p.autoActivate)
                    foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true)) { var m = ps.main; m.playOnAwake = false; }
                n++;
            }
            return n;
        }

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
                    int placed = 0, missing = 0, off = 0, cloths = 0, splines = 0;
                    float worst = 0;
                    var root = new GameObject(w.name);
                    SceneManager.MoveGameObjectToScene(root, scene);

                    foreach (var a in w.actors ?? new List<SceneActor>())
                    {
                        if (a.mesh != null && a.mesh.StartsWith(BasicShapes))
                        {
                            if (BasicShape(a, root.transform, unityPathOf) != null) placed++; else missing++;
                            continue;
                        }
                        if (a.mesh == null || !unityPathOf.TryGetValue(a.mesh, out var meshPath)) { missing++; continue; }
                        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(meshPath);
                        if (prefab == null) { missing++; continue; }
                        var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                        go.name = a.name;
                        go.transform.SetParent(root.transform, false);
                        go.transform.SetPositionAndRotation(Pos(a.pos), Rot(a.rot));
                        go.transform.localScale = Scale(a.scale);
                        ApplyOverrides(go, a, byPath, unityPathOf);
                        if (a.spline != null && a.spline.Present)
                            splines += SplineMeshBender.Bend(go, a.spline, dst.Substring(0, dst.Length - 6) + "_SplineMeshes", $"{a.name}_{placed}");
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
                    var fixedEv = FixedExposureEv(env);
                    var skyPath = dst.Substring(0, dst.Length - 6) + "_Sky.mat";
                    var fogAtRef = SetFog(env?.fog, w.actors, fixedEv.HasValue);
                    if (env?.skySphere != null && env.skySphere.Present && env.skySphere.bp?.zenithColor is { Length: >= 3 })
                    {
                        SetSkySphere(skyPath, env.skySphere, env.fog, fogAtRef);
                        report.Info($"{w.name}: sky sphere -> UE2Unity/SkySphere (blueprint colours, panning clouds, fog over the sky).");
                    }
                    else if (w.lights?.Any(l => l.type == "Sky") == true || env?.atmosphere?.Present == true)
                        SetSky(skyPath, env?.atmosphere);
                    if (env?.atmosphere?.Present == true) TintSunByAtmosphere(root.transform, w.lights, env.atmosphere);
                    var skyLight = w.lights?.FirstOrDefault(l => l.type == "Sky");
                    if (skyLight != null && RenderSettings.skybox != null)
                        report.Info($"{w.name}: " + ApplySkyAmbient(skyLight, UE2Unity.Editor.Settings.UE2UnitySettings.instance.skyOcclusion));
                    var sun = w.lights?.FirstOrDefault(l => l.type == "Directional");
                    var ov = root.GetComponentInChildren<UE2UnityPipelineOverride>();
                    if (ov != null && sun != null && ScenePostProcess.Set(sun.shadowDistance)) ov.shadowDistance = sun.shadowDistance / 100f;
                    var probe = AddReflectionProbe(root.transform);
                    if (probe != null) BakeProbeLater(probe, dst.Substring(0, dst.Length - ".unity".Length) + "_Reflection.exr");
                    // Rendering only works once the import has finished, so meter afterwards.
                    ApplyGrading(pendingProfile, env?.postProcess);
                    if (pendingProfile != null && pendingProfile.TryGet<UnityEngine.Rendering.Universal.ColorAdjustments>(out var caPre)) caPre.postExposure.Override(fixedEv ?? 0f);
                    ApplyBloom(pendingProfile, env?.postProcess, fixedEv ?? 0f);
                    if (fixedEv.HasValue) report.Info($"{w.name}: fixed exposure from UE ({fixedEv.Value:+0.0;-0.0} EV), no metering.");
                    else if (probe != null) { var at = probe.transform.position; var name = w.name; var path = dst; MeterLater(path, at, name, 0, true); }
                    if (prevActive.IsValid() && prevActive != scene && prevActive.isLoaded) SceneManager.SetActiveScene(prevActive);
                    foreach (var tx in w.texts ?? new List<SceneText>()) AddText(tx, root.transform);
                    int particles = AddParticles(w.particles, root.transform, unityPathOf);
                    if (particles > 0) report.Info($"{w.name}: {particles} particle systems placed.");

                    if (pendingProfile != null)
                    {
                        var pp = dst.Substring(0, dst.Length - 6) + "_PostProcess.asset";
                        AssetDatabase.DeleteAsset(pp);
                        AssetDatabase.CreateAsset(pendingProfile, pp);
                        foreach (var c in pendingProfile.components) AssetDatabase.AddObjectToAsset(c, pendingProfile);
                        pendingProfile = null;
                    }
                    EditorSceneManager.SaveScene(scene, dst);
                    report.Info($"{w.name}: {placed} objects, {w.lights?.Count ?? 0} lights" + (cloths > 0 ? $", {cloths} with Cloth" : "") + (splines > 0 ? $", {splines} spline meshes bent" : "") +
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
            // Packs leave a warning in the level for projects without runtime virtual textures (Orasot "!!!!RTV"):
            // in UE the landscape covers it once RVT is on; here it would float over the ground.
            if ((t.text ?? "").IndexOf("virtual texture", System.StringComparison.OrdinalIgnoreCase) >= 0) return;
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
            if (existing != null) { SyncFeatures(existing); return existing; }   // user tweaks to it are kept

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

        /// <summary>
        /// Renderer features the project added after the copy was made (height fog, volumetric light, character
        /// effects) are copied into the converted levels' renderers, so those levels render like the rest of the game.
        /// Features already there (same type) keep their settings.
        /// </summary>
        static void SyncFeatures(UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset dst)
        {
            var src = (UE2UnityPipelineOverride.Original ?? UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline)
                      as UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
            if (src == null || src == dst) return;
            var srcList = new SerializedObject(src).FindProperty("m_RendererDataList");
            var dstList = new SerializedObject(dst).FindProperty("m_RendererDataList");
            for (int i = 0; i < Mathf.Min(srcList.arraySize, dstList.arraySize); i++)
            {
                var from = srcList.GetArrayElementAtIndex(i).objectReferenceValue as UnityEngine.Rendering.Universal.ScriptableRendererData;
                var to = dstList.GetArrayElementAtIndex(i).objectReferenceValue as UnityEngine.Rendering.Universal.ScriptableRendererData;
                if (from == null || to == null || from == to) continue;
                var so = new SerializedObject(to);
                var feats = so.FindProperty("m_RendererFeatures");
                var map = so.FindProperty("m_RendererFeatureMap");
                bool changed = false;
                foreach (var f in from.rendererFeatures)
                {
                    if (f == null || to.rendererFeatures.Any(g => g != null && g.GetType() == f.GetType())) continue;
                    var c = UnityEngine.Object.Instantiate(f);
                    c.name = f.name;
                    AssetDatabase.AddObjectToAsset(c, to);
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(c, out string _, out long id);
                    feats.arraySize++; feats.GetArrayElementAtIndex(feats.arraySize - 1).objectReferenceValue = c;
                    map.arraySize++; map.GetArrayElementAtIndex(map.arraySize - 1).longValue = id;
                    changed = true;
                }
                if (!changed) continue;
                so.ApplyModifiedPropertiesWithoutUndo();
                to.SetDirty();
                EditorUtility.SetDirty(to);
            }
            AssetDatabase.SaveAssets();
        }

        const string BasicShapes = "/Engine/BasicShapes/";

        /// <summary>
        /// UE engine basic shapes (a lake is often a scaled Plane with a water material) as Unity primitives.
        /// UE's are 1 m across (100 cm); Unity's Plane is 10 m across and its Cylinder 2 m tall.
        /// </summary>
        static GameObject BasicShape(SceneActor a, Transform parent, Dictionary<string, string> unityPathOf)
        {
            var shape = a.mesh.Substring(BasicShapes.Length).Split('.')[0];
            PrimitiveType? pt = shape switch
            {
                "Plane" => PrimitiveType.Plane, "Cube" => PrimitiveType.Cube, "Sphere" => PrimitiveType.Sphere,
                "Cylinder" => PrimitiveType.Cylinder, _ => null,
            };
            if (pt == null) return null;
            var go = GameObject.CreatePrimitive(pt.Value);
            go.name = a.name;
            go.transform.SetParent(parent, false);
            go.transform.SetPositionAndRotation(Pos(a.pos), Rot(a.rot));
            var unit = pt == PrimitiveType.Plane ? new Vector3(0.1f, 1f, 0.1f) : pt == PrimitiveType.Cylinder ? new Vector3(1f, 0.5f, 1f) : Vector3.one;
            go.transform.localScale = Vector3.Scale(Scale(a.scale), unit);
            if (pt == PrimitiveType.Plane) Object.DestroyImmediate(go.GetComponent<Collider>());   // water/decor planes: no collision
            var matPath = a.materials?.FirstOrDefault(m => !string.IsNullOrEmpty(m));
            if (matPath != null && unityPathOf.TryGetValue(matPath, out var mp))
            {
                var mat = AssetDatabase.LoadAssetAtPath<Material>(mp);
                if (mat != null) go.GetComponent<Renderer>().sharedMaterial = mat;
            }
            GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.BatchingStatic);
            return go;
        }

        static UnityEngine.Rendering.VolumeProfile pendingProfile;

        /// <summary>
        /// Unity post exposure (EV) for a level whose UE exposure is fixed, or null when UE adapts (then it is metered).
        /// UE: pixel = luminance * 1 / (1.2 * 2^EV100) * 2^bias, and a white diffuse surface under E lux has luminance E/pi.
        /// URP: pixel = albedo * light intensity, with the UE lux used as-is. So Unity EV = bias - log2(1.2) - EV100 - log2(pi).
        /// </summary>
        static float? FixedExposureEv(SceneEnvironment env)
        {
            var pp = env?.postProcess;
            var def = env?.exposureDefaults;
            bool extended = def == null || !def.present || def.extendedRange;
            bool Has(float v) => pp != null && pp.present && ScenePostProcess.Set(v);
            float bias = Has(pp?.exposureBias ?? 0) ? pp.exposureBias : (def != null && def.present ? def.bias : 0f);
            float? ev100 = null;
            if (pp != null && pp.present && (pp.exposureMethod ?? "").Contains("MANUAL"))
            {
                // Manual: EV100 from the physical camera when applied, else 0 (exposure = bias only).
                ev100 = pp.physicalCamera && Has(pp.iso) && Has(pp.shutter) && Has(pp.aperture) && pp.iso > 0 && pp.shutter > 0
                    ? Mathf.Log(pp.aperture * pp.aperture * pp.shutter * 100f / pp.iso, 2)   // shutter is 1/s in UE
                    : 0f;
            }
            else if (Has(pp?.exposureMin ?? 0) && Has(pp?.exposureMax ?? 0) && Mathf.Abs(pp.exposureMax - pp.exposureMin) < 1e-3f)
                ev100 = extended ? pp.exposureMin : Mathf.Log(Mathf.Max(pp.exposureMin, 1e-4f) * 100f / 12.5f, 2);   // old range: brightness in cd/m2
            else if (def != null && def.present && !def.autoExposure && !(pp != null && pp.present && (Has(pp.exposureMin) || Has(pp.exposureMax))))
                ev100 = 0f;   // auto exposure off by default: fixed at EV100 0
            if (!ev100.HasValue) return null;
            return Mathf.Clamp(bias - Mathf.Log(1.2f, 2) - ev100.Value - Mathf.Log(Mathf.PI, 2), -10f, 10f);
        }

        /// <summary>UE colour grading of the level-wide post-process volume -> URP Color Adjustments, Lift Gamma Gain, Vignette.</summary>
        static void ApplyGrading(UnityEngine.Rendering.VolumeProfile profile, ScenePostProcess pp)
        {
            if (profile == null || pp == null || !pp.present) return;
            if (!profile.TryGet<UnityEngine.Rendering.Universal.ColorAdjustments>(out var ca)) ca = profile.Add<UnityEngine.Rendering.Universal.ColorAdjustments>(true);
            float Avg(float[] v) => (v[0] + v[1] + v[2]) / 3f * v[3];   // UE: rgb per channel, w scales all
            if (pp.saturation is { Length: 4 }) ca.saturation.Override(Mathf.Clamp((Avg(pp.saturation) - 1f) * 100f, -100f, 100f));
            if (pp.contrast is { Length: 4 }) ca.contrast.Override(Mathf.Clamp(UeFilmicContrast + (Avg(pp.contrast) - 1f) * 100f, -100f, 100f));
            if (pp.gamma != null || pp.gain != null)
            {
                if (!profile.TryGet<UnityEngine.Rendering.Universal.LiftGammaGain>(out var lgg)) lgg = profile.Add<UnityEngine.Rendering.Universal.LiftGammaGain>(true);
                // URP: rgb = colour of the wheel (1 = neutral), w = offset (-1..1). UE gamma > 1 brightens midtones.
                Vector4 Wheel(float[] v) { float a = (v[0] + v[1] + v[2]) / 3f; return new Vector4(v[0] / a, v[1] / a, v[2] / a, Mathf.Clamp(a * v[3] - 1f, -1f, 1f)); }
                if (pp.gamma is { Length: 4 }) lgg.gamma.Override(Wheel(pp.gamma));
                if (pp.gain is { Length: 4 }) lgg.gain.Override(Wheel(pp.gain));
            }
            if (ScenePostProcess.Set(pp.vignette) && pp.vignette > 0f)
            {
                if (!profile.TryGet<UnityEngine.Rendering.Universal.Vignette>(out var vg)) vg = profile.Add<UnityEngine.Rendering.Universal.Vignette>(true);
                vg.intensity.Override(Mathf.Clamp01(pp.vignette * 0.5f));   // UE's vignette is much softer than URP's
                vg.smoothness.Override(0.5f);
            }
        }
        /// <summary>
        /// UE blooms by default (intensity 0.675) even when no volume overrides it; that halo is what makes
        /// emissive props read as glowing. URP applies post exposure after bloom, so the threshold is put in
        /// scene units: whatever ends up brighter than ~white once exposed blooms.
        /// </summary>
        static void ApplyBloom(UnityEngine.Rendering.VolumeProfile profile, ScenePostProcess pp, float ev)
        {
            if (profile == null) return;
            float intensity = pp != null && pp.present && ScenePostProcess.Set(pp.bloom) ? pp.bloom : UeDefaultBloom;
            if (!profile.TryGet<UnityEngine.Rendering.Universal.Bloom>(out var bl)) bl = profile.Add<UnityEngine.Rendering.Universal.Bloom>(true);
            bl.active = intensity > 0f;
            bl.intensity.Override(intensity * BloomScale);
            bl.threshold.Override(BloomThreshold(ev));
            bl.scatter.Override(0.7f);
        }
        // URP's threshold is in gamma space; BloomWhite = exposed brightness where bloom starts.
        static float BloomThreshold(float ev) => Mathf.Pow(BloomWhite / Mathf.Pow(2f, ev), 1f / 2.2f);
        const float UeDefaultBloom = 0.675f, BloomScale = 1f, BloomWhite = 0.5f;
        const float UeFilmicContrast = -28f;
        // UE meters to ~18% grey and then applies its exposure compensation; calibrated against UE.
        const float ExposureBiasEv = 1f;

        /// <summary>UE metals reflect the level around them (Lumen / captured sky). Without a probe Unity
        /// reflects the bare skybox, whose dark lower half makes polished armor look black.</summary>
        /// <summary>Objects bigger than this (m, bounds diagonal) are backdrops: distant mountains, sky planets, cloud cards.</summary>
        const float GiantObjectSize = 500f;

        /// <summary>Bakes the scene's probe into a cubemap asset once the editor can render (a few ticks after the
        /// import), assigns it and saves the scene.</summary>
        static void BakeProbeLater(ReflectionProbe probe, string cubemapPath)
        {
            double due = EditorApplication.timeSinceStartup + 1.5;
            void Tick()
            {
                if (EditorApplication.timeSinceStartup < due) return;
                EditorApplication.update -= Tick;
                if (probe == null) return;
                if (!UnityEditor.Lightmapping.BakeReflectionProbe(probe, cubemapPath)) { Debug.LogWarning($"[UE2Unity] reflection probe bake failed: {cubemapPath}"); return; }
                AssetDatabase.ImportAsset(cubemapPath);
                probe.customBakedTexture = AssetDatabase.LoadAssetAtPath<Texture>(cubemapPath);
                var scene = probe.gameObject.scene;
                EditorSceneManager.MarkSceneDirty(scene);
                if (scene.IsValid() && !string.IsNullOrEmpty(scene.path)) EditorSceneManager.SaveScene(scene);
            }
            EditorApplication.update += Tick;
        }

        static ReflectionProbe AddReflectionProbe(Transform root)
        {
            var rs = root.GetComponentsInChildren<Renderer>();
            if (rs.Length == 0) return null;
            var b = rs[0].bounds;
            foreach (var r in rs.Skip(1)) b.Encapsulate(r.bounds);
            var go = new GameObject("ReflectionProbe");
            go.transform.SetParent(root, false);
            // Where the playable content is: the median position of the ordinary-sized objects. The centre of the
            // bounds is useless in maps with backdrop mountains, sky planets or cloud cards kilometres away (it can
            // land inside a cloud, and metering exposure there sees only fog).
            var small = rs.Where(r => r.bounds.size.magnitude < GiantObjectSize).Select(r => r.bounds.center).ToList();
            if (small.Count == 0) small = rs.Select(r => r.bounds.center).ToList();
            float Median(System.Func<Vector3, float> f) { var v = small.Select(f).OrderBy(x => x).ToList(); return v[v.Count / 2]; }
            var c = new Vector3(Median(q => q.x), 0f, Median(q => q.z));
            // About eye height above the topmost ground there (terrain or ordinary meshes; giant backdrops,
            // cloud cards and triggers don't count).
            float ground = Median(q => q.y);
            Physics.SyncTransforms();
            var hits = Physics.RaycastAll(new Vector3(c.x, b.max.y + 10f, c.z), Vector3.down, b.size.y + 20f)
                .Where(h => !h.collider.isTrigger && (h.collider is TerrainCollider || h.collider.bounds.size.magnitude < GiantObjectSize))
                .OrderBy(h => h.distance).ToList();
            if (hits.Count > 0) ground = hits[0].point.y;
            else foreach (var t in root.GetComponentsInChildren<Terrain>())
                ground = Mathf.Max(ground, t.SampleHeight(c) + t.transform.position.y);
            go.transform.position = new Vector3(c.x, ground + 1.6f, c.z);
            var p = go.AddComponent<ReflectionProbe>();
            // Custom = a cubemap saved next to the scene (baked by BakeProbeLater): works in the editor too; a
            // realtime "on awake" probe stays black until Play and every smooth surface reflects black.
            p.mode = UnityEngine.Rendering.ReflectionProbeMode.Custom;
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
                if (profile.TryGet<UnityEngine.Rendering.Universal.Bloom>(out var bl)) bl.threshold.Override(BloomThreshold(ev));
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
        /// <summary>
        /// UE BP_Sky_Sphere (M_Sky_Panning_Clouds2) -> UE2Unity/SkySphere skybox with the blueprint's colours. Emissive
        /// colours are scaled like every UE luminance under the fixed exposure (x pi). UE's height fog also covers the
        /// sky sphere, so the skybox gets the fog density at the content's height and the falloff per metre.
        /// </summary>
        static void SetSkySphere(string path, SceneSkySphere sky, SceneFog fog, float fogPerMetreAtRef)
        {
            var sh = Shader.Find("UE2Unity/SkySphere");
            if (sh == null) { SetSky(path, null); return; }
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null) { mat = new Material(sh); AssetDatabase.CreateAsset(mat, path); }
            mat.shader = sh;
            var bp = sky.bp;
            Color C(float[] v, Color d) => v is { Length: >= 3 } ? new Color(v[0], v[1], v[2]) : d;
            bool Set(float v) => v > -1e8f;
            mat.SetColor("_ZenithColor", C(bp.zenithColor, new Color(0.085f, 0.154f, 0.35f)).gamma);
            mat.SetColor("_HorizonColor", C(bp.horizonColor, new Color(0.94f, 1f, 1f)).gamma);
            mat.SetColor("_CloudColor", C(bp.cloudColor, new Color(0.717f, 0.782f, 0.885f)).gamma);
            mat.SetColor("_OverallColor", C(bp.overallColor, Color.white).gamma);
            if (Set(bp.horizonFalloff)) mat.SetFloat("_HorizonFalloff", bp.horizonFalloff);
            if (Set(bp.cloudOpacity)) mat.SetFloat("_CloudOpacity", bp.cloudOpacity);
            if (Set(bp.cloudSpeed)) mat.SetFloat("_CloudSpeed", bp.cloudSpeed);
            if (Set(bp.sunBrightness)) mat.SetFloat("_SunBrightness", bp.sunBrightness);
            if (Set(bp.starsBrightness)) mat.SetFloat("_StarsBrightness", bp.starsBrightness);
            if (Set(bp.sunHeight)) mat.SetFloat("_SunHeight", bp.sunHeight);
            mat.SetFloat("_EmissiveScale", MaterialImporter.EmissiveToUnity);
            if (fog != null && fog.Present)
            {
                mat.SetColor("_SkyFogColor", RenderSettings.fogColor);
                mat.SetFloat("_SkyFogDensity", fogPerMetreAtRef);
                mat.SetFloat("_SkyFogFalloff", Mathf.Max(fog.heightFalloff / 10f, 1e-4f));   // per 1000 cm -> per m
            }
            else mat.SetFloat("_SkyFogDensity", 0f);
            EditorUtility.SetDirty(mat);
            RenderSettings.skybox = mat;
            RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Skybox;
            DynamicGI.UpdateEnvironment();
        }

        /// <summary>
        /// If the project has its own height fog (a URP VolumeComponent implementing IUE2UnityHeightFog), add it to the
        /// level's post-process volume and fill it with UE's ExponentialHeightFog, same maths, in metres.
        /// UE: density and falloff are per 1000 cm (so /10 per metre), heights and distances in cm.
        /// </summary>
        static bool ApplyProjectHeightFog(SceneFog fog, Color colour, bool fixedExposure)
        {
            if (pendingProfile == null) return false;
            var type = TypeCache.GetTypesDerivedFrom<IUE2UnityHeightFog>()
                .FirstOrDefault(t => typeof(UnityEngine.Rendering.VolumeComponent).IsAssignableFrom(t) && !t.IsAbstract);
            if (type == null) return false;
            var comp = pendingProfile.components.FirstOrDefault(x => x != null && x.GetType() == type) ?? pendingProfile.Add(type, true);
            var dc = fog.directionalColor is { Length: >= 3 } ? new Color(fog.directionalColor[0], fog.directionalColor[1], fog.directionalColor[2]) : Color.black;
            if (fixedExposure) dc = new Color(dc.r * MaterialImporter.EmissiveToUnity, dc.g * MaterialImporter.EmissiveToUnity, dc.b * MaterialImporter.EmissiveToUnity);
            ((IUE2UnityHeightFog)comp).ApplyFromUnreal(new UE2UnityHeightFogData
            {
                density1 = fog.density / 10f, height1 = fog.height / 100f, falloff1 = fog.heightFalloff / 10f,
                density2 = fog.secondDensity / 10f, height2 = (fog.height + fog.secondOffset) / 100f, falloff2 = fog.secondFalloff / 10f,
                color = colour,
                startDistance = fog.startDistance / 100f,
                maxOpacity = fog.maxOpacity,
                cutoffDistance = fog.cutoffDistance / 100f,
                directionalColor = dc,
                directionalExponent = fog.directionalExponent,
                directionalStart = fog.directionalStart / 100f,
            });
            return true;
        }

        /// <returns>The fog density (1/m) at the content's height, for the skybox; 0 without fog.</returns>
        static float SetFog(SceneFog fog, List<SceneActor> actors, bool fixedExposure)
        {
            RenderSettings.fog = fog != null && fog.Present;
            if (!RenderSettings.fog) return 0f;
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
            // Fixed exposure: the inscattering colour is a luminance and gets the same x pi as every UE emissive,
            // so it lands at UE's brightness after the post exposure. Metered levels rescale it later.
            RenderSettings.fogColor = fixedExposure ? new Color(c.r * MaterialImporter.EmissiveToUnity, c.g * MaterialImporter.EmissiveToUnity, c.b * MaterialImporter.EmissiveToUnity).gamma : (m > 1 ? c / m : c).gamma;   // UE colours are linear
            if (ApplyProjectHeightFog(fog, fixedExposure ? new Color(c.r * MaterialImporter.EmissiveToUnity, c.g * MaterialImporter.EmissiveToUnity, c.b * MaterialImporter.EmissiveToUnity) : (m > 1 ? c / m : c), fixedExposure))
                RenderSettings.fog = false;   // the project's height fog replaces Unity's distance fog
            return perMetre;
        }

        /// <summary>
        /// UE SkyLight -> Unity Trilight ambient. Unity derives the ambient from the bare skybox (both hemispheres, no
        /// tint); UE's SkyLight shows the sky's upper hemisphere only ("lower hemisphere is solid colour", black by
        /// default), tinted by its light colour, times its intensity, and is then occluded by the level (scene capture,
        /// Lumen / DFAO), which Unity cannot do: <paramref name="occlusion"/> stands for that. The skybox irradiance is
        /// read from Unity's own probe, the lower hemisphere's share removed, and the three Trilight colours solved so
        /// that Unity's probe gives the target irradiance up, sideways and down.
        /// </summary>
        public static string ApplySkyAmbient(SceneLight sky, float occlusion)
        {
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Skybox;
            RenderSettings.ambientIntensity = 1f;
            DynamicGI.UpdateEnvironment();
            var dirs = new[] { Vector3.up, Vector3.right, Vector3.left, Vector3.forward, Vector3.back, Vector3.down };
            var ev = new Color[dirs.Length];
            RenderSettings.ambientProbe.Evaluate(dirs, ev);
            Color up = ev[0], side = (ev[1] + ev[2] + ev[3] + ev[4]) * 0.25f, down = ev[5];

            bool lowerSolid = sky.lowerHemisphere != 0;   // UE default: on
            Color lower = lowerSolid && sky.lowerHemisphereColor is { Length: >= 3 } ? new Color(sky.lowerHemisphereColor[0], sky.lowerHemisphereColor[1], sky.lowerHemisphereColor[2]) : Color.black;
            Color tUp = up, tSide = side, tDown = down;
            if (lowerSolid)
            {
                // Sideways normals see half of each hemisphere; the upper half's share follows up vs down.
                Color share = new Color(up.r / Mathf.Max(up.r + down.r, 1e-4f), up.g / Mathf.Max(up.g + down.g, 1e-4f), up.b / Mathf.Max(up.b + down.b, 1e-4f));
                tSide = side * share + lower * 0.5f;
                tDown = lower;
            }
            var tint = sky.color is { Length: >= 3 } ? new Color(sky.color[0], sky.color[1], sky.color[2]).linear : Color.white;   // UE FColor = sRGB
            float k = Mathf.Max(sky.intensity, 0f) * occlusion;
            tUp *= tint * k; tSide *= tint * k; tDown *= tint * k;

            // Unity's Trilight -> SH response, measured per basis colour (linear in each channel).
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            var m = new float[3, 3];
            for (int b = 0; b < 3; b++)
            {
                RenderSettings.ambientSkyColor = b == 0 ? Color.white : Color.black;
                RenderSettings.ambientEquatorColor = b == 1 ? Color.white : Color.black;
                RenderSettings.ambientGroundColor = b == 2 ? Color.white : Color.black;
                var r = new Color[3];
                RenderSettings.ambientProbe.Evaluate(new[] { Vector3.up, Vector3.right, Vector3.down }, r);
                m[0, b] = r[0].r; m[1, b] = r[1].r; m[2, b] = r[2].r;
            }
            Color sk = default, eq = default, gr = default;
            for (int ch = 0; ch < 3; ch++)
            {
                var x = Solve3(m, tUp[ch], tSide[ch], tDown[ch]);
                sk[ch] = Mathf.Max(0, x[0]); eq[ch] = Mathf.Max(0, x[1]); gr[ch] = Mathf.Max(0, x[2]);
            }
            sk.a = eq.a = gr.a = 1;
            RenderSettings.ambientSkyColor = sk.gamma;   // colours are stored gamma-encoded
            RenderSettings.ambientEquatorColor = eq.gamma;
            RenderSettings.ambientGroundColor = gr.gamma;
            return $"sky light -> trilight ambient (up {tUp.grayscale:F2}, side {tSide.grayscale:F2}, down {tDown.grayscale:F2}; " +
                   $"intensity {sky.intensity:F2}, sky occlusion {occlusion:F2}{(lowerSolid ? ", lower hemisphere solid" : "")}).";
        }

        static float[] Solve3(float[,] a, float b0, float b1, float b2)
        {
            float Det(float[,] q) => q[0, 0] * (q[1, 1] * q[2, 2] - q[1, 2] * q[2, 1]) - q[0, 1] * (q[1, 0] * q[2, 2] - q[1, 2] * q[2, 0]) + q[0, 2] * (q[1, 0] * q[2, 1] - q[1, 1] * q[2, 0]);
            float d = Det(a);
            if (Mathf.Abs(d) < 1e-8f) return new[] { b0, b1, b2 };
            var bb = new[] { b0, b1, b2 };
            var x = new float[3];
            for (int c = 0; c < 3; c++)
            {
                var q = (float[,])a.Clone();
                for (int r = 0; r < 3; r++) q[r, c] = bb[r];
                x[c] = Det(q) / d;
            }
            return x;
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
