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

        public static void Import(List<ManifestAsset> worlds, Dictionary<string, ManifestAsset> byPath,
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

                    foreach (var l in w.lights ?? new List<SceneLight>()) AddLight(l, root.transform);
                    foreach (var tx in w.texts ?? new List<SceneText>()) AddText(tx, root.transform);
                    AddPostProcess(root.transform);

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
            if (swap.Count == 0) return;
            foreach (var r in go.GetComponentsInChildren<Renderer>())
                r.sharedMaterials = r.sharedMaterials.Select(m => m != null && swap.TryGetValue(m, out var o) ? o : m).ToArray();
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
            vol.sharedProfile = profile;
            pendingProfile = profile;
        }

        static UnityEngine.Rendering.VolumeProfile pendingProfile;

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
                    light.intensity = Mathf.Clamp(l.intensity * 0.2f, 0.2f, 5f);   // UE lux -> Unity (approx., with ACES below)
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
