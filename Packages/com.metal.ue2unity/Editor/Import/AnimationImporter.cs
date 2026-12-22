using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UE2Unity.Editor.Settings;
using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    public sealed class ImportReport
    {
        public int Created, Updated, Unchanged, Protected, Failed;
        public readonly List<(bool error, string msg)> Messages = new();
        public string OutputFolder;
        public void Error(string m) { Failed++; Messages.Add((true, m)); }
        public void Info(string m) => Messages.Add((false, m));
    }

    /// <summary>
    /// Copies exported FBX files into the Unity project and configures them:
    /// skeletal meshes become Humanoid/Generic avatars; animations reuse that avatar,
    /// get root-motion settings, loop flags and AnimationEvents from UE notifies.
    /// </summary>
    public static class AnimationImporter
    {
        const string StateFile = "_ue2unity.json";
        public const int ImporterVersion = 23;  // 23: plants master ("Virtual Texture Coverage") blends into the landscape colour only over a short skirt at the foot (plantBlendHeight, 0.15 m), not over the whole plant: flowers, weeds and leaf cards were painted with the ground colour and the meadow read as empty grass. 22: no landscape-colour blend on plants that hang (no height above the pivot): the texture-V fallback painted whole vines with the ground colour. 21: animation float curves -> clip curves (Animator parameters), curve assets -> UECurveAsset. 20: Cascade particles -> ParticleSystem prefabs, placed in levels. 19: UV-map palette kept when the graph feeds it to Base Color. 18: albedo must reach Base Color in the graph, water colour skips absorption. 17: distant-terrain splat baked, UE height fog -> project height fog, UE default bloom. 16: emissive x pi, stylized shader with cloud colour and terrain blend, static switches. 15: cloud cards, planets, sky sphere, landscape grass. 14: whole-word pack names, probe on the ground. 13: scored base colour/tint, utility textures skipped, landscape layer colours, linear fog

        public static ImportReport Import(string stagingDir, Manifest m, UE2UnitySettings s, Action<float, string> progress = null)
        {
            var report = new ImportReport();
            var outRoot = s.outputRoot.TrimEnd('/');   // mirrors /Game directly under the output root
            report.OutputFolder = outRoot;
            Directory.CreateDirectory(outRoot);

            var statePath = Path.Combine(outRoot, StateFile);
            var state = File.Exists(statePath) ? JsonUtility.FromJson<ConversionState>(File.ReadAllText(statePath)) ?? new ConversionState() : new ConversionState();

            var ok = m.assets.Where(a => a.status == "ok" && !string.IsNullOrEmpty(a.file)).ToList();
            foreach (var a in m.assets.Where(a => a.status == "error")) report.Error($"{a.uePath}: {a.reason}");
            var rulesChanged = state.importerVersion != ImporterVersion;
            state.importerVersion = ImporterVersion;

            // uePath -> unity asset path, for avatar lookups
            var unityPathOf = new Dictionary<string, string>();
            foreach (var a in ok) unityPathOf[a.uePath] = UnityPathFor(outRoot, a.file);
            foreach (var e in state.entries) unityPathOf.TryAdd(e.uePath, e.unityPath);

            var textures = ok.Where(a => a.type == "Texture2D").ToList();
            var materials = m.assets.Where(a => a.status == "ok" && (a.type == "Material" || a.type == "MaterialInstanceConstant")).ToList();
            var meshes = ok.Where(a => a.type == "SkeletalMesh" || a.type == "StaticMesh").ToList();
            var anims = ok.Where(a => a.type == "AnimSequence").ToList();
            int done = 0, total = ok.Count;

            // Pass 0: textures, then materials (meshes remap their slots to these).
            CopyBatch(stagingDir, textures, unityPathOf, state, report, s, rulesChanged, () => progress?.Invoke((float)++done / total, "Textures"));
            if (materials.Count > 0)
            {
                progress?.Invoke((float)done / total, "Materials");
                MaterialImporter.Import(stagingDir, materials, textures.ToDictionary(t => t.uePath), unityPathOf, outRoot, state, rulesChanged, report);
            }

            // Pass 1: meshes (avatars must exist before animations import).
            var changedMeshes = CopyBatch(stagingDir, meshes, unityPathOf, state, report, s, rulesChanged, () => progress?.Invoke((float)++done / total, "Meshes"));
            foreach (var path in changedMeshes)
                if (meshes.Any(a => a.type == "SkeletalMesh" && unityPathOf[a.uePath] == path)) ApplyHumanMapIfNeeded(path, s, report);

            // Plants that blend into the landscape colour need their height (the shader measures from the pivot).
            MaterialImporter.FitPlantHeights(meshes.Where(a => a.type == "StaticMesh" && unityPathOf.ContainsKey(a.uePath)).Select(a => unityPathOf[a.uePath]), report);

            // Pass 2: animations.
            CopyBatch(stagingDir, anims, unityPathOf, state, report, s, rulesChanged, () => progress?.Invoke((float)++done / total, "Animations"));

            // Pass 3: BlendSpaces / Montages (built from the clips above).
            var composites = m.assets.Where(a => a.status == "ok" && (a.type == "BlendSpace" || a.type == "BlendSpace1D" || a.type == "AnimMontage")).ToList();
            if (composites.Count > 0)
            {
                progress?.Invoke(1f, "BlendSpaces and Montages");
                CompositeImporter.Import(composites, unityPathOf, outRoot, state, rulesChanged, report);
            }

            // Pass 3b: Cascade particle systems -> prefabs (levels place them).
            var particleSystems = m.assets.Where(a => a.status == "ok" && a.type == "ParticleSystem").ToList();
            if (particleSystems.Count > 0)
            {
                progress?.Invoke(1f, "Particles");
                var byPathP = m.assets.GroupBy(a => a.uePath).ToDictionary(g => g.Key, g => g.First());
                ParticleImporter.Import(particleSystems, byPathP, unityPathOf, outRoot, report);
            }

            // Pass 3c: curve assets (CurveFloat / CurveVector / CurveLinearColor) -> UECurveAsset.
            var curveAssets = m.assets.Where(a => a.status == "ok" && (a.type == "CurveFloat" || a.type == "CurveVector" || a.type == "CurveLinearColor")).ToList();
            if (curveAssets.Count > 0)
            {
                progress?.Invoke(1f, "Curves");
                CurveImporter.Import(curveAssets, outRoot, state, rulesChanged, report);
            }

            // Pass 4: levels (placed meshes + overrides + lights).
            var worlds = m.assets.Where(a => a.status == "ok" && a.type == "World").ToList();
            if (worlds.Count > 0)
            {
                progress?.Invoke(1f, "Scenes");
                var byPath = m.assets.GroupBy(a => a.uePath).ToDictionary(g => g.Key, g => g.First());
                SceneImporter.Import(stagingDir, worlds, byPath, unityPathOf, outRoot, report);
            }

            File.WriteAllText(statePath, JsonUtility.ToJson(state, true));
            AssetDatabase.ImportAsset(statePath);
            return report;
        }

        static string UnityPathFor(string outRoot, string file)
        {
            // "fbx/Characters/X/A.fbx" -> "<outRoot>/Characters/X/A.fbx" (mirrors /Game)
            var rel = file.StartsWith("fbx/") || file.StartsWith("tex/") ? file.Substring(4) : file;
            return $"{outRoot}/{rel}";
        }

        static List<string> CopyBatch(string stagingDir, List<ManifestAsset> items, Dictionary<string, string> unityPathOf,
            ConversionState state, ImportReport report, UE2UnitySettings s, bool rulesChanged, Action tick)
        {
            var changed = new List<string>();
            try
            {
                AssetDatabase.StartAssetEditing();
                foreach (var a in items)
                {
                    tick();
                    var dst = unityPathOf[a.uePath];
                    var prev = state.Get(a.uePath);
                    var exists = File.Exists(dst);
                    if (prev != null && prev.editedInUnity && exists) { report.Protected++; continue; }
                    if (!rulesChanged && prev != null && exists && prev.hash == a.hash && !string.IsNullOrEmpty(a.hash)) { report.Unchanged++; continue; }

                    var src = Path.Combine(stagingDir, a.file);
                    if (!File.Exists(src)) { report.Error($"{a.uePath}: FBX missing from staging"); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.Copy(src, dst, true);

                    UE2UnityPostprocessor.Pending[dst] = new UE2UnityPostprocessor.Job
                    {
                        Asset = a, Settings = s,
                        AvatarSource = a.type == "AnimSequence" && a.referenceMesh != null && unityPathOf.TryGetValue(a.referenceMesh, out var mp) ? mp : null,
                        Materials = (a.materials ?? new List<MaterialSlot>())
                            .Where(sl => sl.material != null && unityPathOf.ContainsKey(sl.material))
                            .Select(sl => (sl, unityPathOf[sl.material])).ToList(),
                    };
                    AssetDatabase.ImportAsset(dst, ImportAssetOptions.ForceUpdate);
                    if (exists) report.Updated++; else report.Created++;
                    state.Set(a.uePath, dst, a.hash);
                    changed.Add(dst);
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();   // imports run here, through UE2UnityPostprocessor
            }
            foreach (var p in changed) UE2UnityPostprocessor.Pending.Remove(p);
            return changed;
        }

        /// <summary>
        /// Unity's auto-mapper handles UE5 Mannequin names correctly (verified: an explicit map
        /// built on top of it produced an upside-down retarget). Only when auto-mapping fails do
        /// we fall back to the known Mannequin map.
        /// </summary>
        static void ApplyHumanMapIfNeeded(string meshPath, UE2UnitySettings s, ImportReport report)
        {
            if (s.defaultRig != RigMode.Humanoid) return;
            if (AssetImporter.GetAtPath(meshPath) is not ModelImporter mi) return;

            var av = AssetDatabase.LoadAllAssetsAtPath(meshPath).OfType<Avatar>().FirstOrDefault();
            if (av != null && av.isValid && av.isHuman)
            {
                report.Info($"{Path.GetFileName(meshPath)}: Humanoid Avatar created ({mi.humanDescription.human.Length} bones).");
                return;
            }

            var hd = mi.humanDescription;
            var boneNames = new HashSet<string>((hd.skeleton ?? Array.Empty<SkeletonBone>()).Select(b => b.name));
            var map = HumanBoneMap.UE5Mannequin.Where(kv => boneNames.Contains(kv.Value)).ToList();
            if (map.Count < 15)
            {
                // Modular parts (helmets, boots...) carry a partial skeleton: Generic is the right rig for them.
                mi.animationType = ModelImporterAnimationType.Generic;
                mi.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
                mi.SaveAndReimport();
                report.Info($"{Path.GetFileName(meshPath)}: partial skeleton, imported with a Generic rig.");
                return;
            }
            hd.human = map.Select(kv => new HumanBone
            {
                humanName = kv.Key, boneName = kv.Value, limit = new HumanLimit { useDefaultValues = true },
            }).ToArray();
            mi.humanDescription = hd;
            mi.SaveAndReimport();
            av = AssetDatabase.LoadAllAssetsAtPath(meshPath).OfType<Avatar>().FirstOrDefault();
            if (av == null || !av.isValid || !av.isHuman)
            {
                mi.animationType = ModelImporterAnimationType.Generic;
                mi.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
                mi.SaveAndReimport();
                report.Info($"{Path.GetFileName(meshPath)}: not a full humanoid, imported with a Generic rig.");
            }
            else report.Info($"{Path.GetFileName(meshPath)}: Humanoid Avatar built from the Mannequin map ({map.Count} bones).");
        }
    }
    /// <summary>Applies importer settings to FBX files being imported by AnimationImporter.</summary>
    public sealed class UE2UnityPostprocessor : AssetPostprocessor
    {
        public sealed class Job
        {
            public ManifestAsset Asset;
            public UE2UnitySettings Settings;
            public string AvatarSource;   // unity path of the reference mesh (animations)
            public List<(MaterialSlot slot, string unityPath)> Materials = new();
            public int Colliders;
        }

        void OnPreprocessTexture()
        {
            if (!Pending.TryGetValue(assetPath, out var job)) return;
            var ti = (TextureImporter)assetImporter;
            if (job.Asset.isNormalMap)
            {
                ti.textureType = TextureImporterType.NormalMap;
                ti.flipGreenChannel = true;   // UE normals are DirectX (Y-), Unity expects OpenGL (Y+)
            }
            else ti.sRGBTexture = job.Asset.srgb;
        }

        static void RemapMaterials(ModelImporter mi, Job job)
        {
            mi.materialImportMode = ModelImporterMaterialImportMode.ImportViaMaterialDescription;
            foreach (var (slot, path) in job.Materials)
            {
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat == null) continue;
                // UE's FBX exporter names materials after the material asset; slot names are a fallback.
                foreach (var n in new[] { slot.materialName, slot.slot }.Where(n => !string.IsNullOrEmpty(n)).Distinct())
                    mi.AddRemap(new AssetImporter.SourceAssetIdentifier(typeof(Material), n), mat);
            }
        }

        public static readonly Dictionary<string, Job> Pending = new();

        const float VerticalRootMotionCm = 10f;   // UE root Z displacement above this => vertical root motion

        static readonly string[] LoopHints = { "loop", "idle", "walk", "jog", "run", "sprint", "cycle", "strafe", "crouch_fwd" };

        public override int GetPostprocessOrder() => 100;

        void OnPreprocessModel()
        {
            if (!Pending.TryGetValue(assetPath, out var job)) return;
            var mi = (ModelImporter)assetImporter;
            var a = job.Asset;
            var human = job.Settings.defaultRig == RigMode.Humanoid;

            mi.globalScale = 1f;
            mi.useFileScale = true;      // UE exports cm; Unity converts units
            mi.bakeAxisConversion = true;  // UE is Z-up: bake the conversion into mesh/clips instead of a -90° root rotation

            if (a.type == "SkeletalMesh")
            {
                mi.importAnimation = false;
                mi.animationType = human ? ModelImporterAnimationType.Human : ModelImporterAnimationType.Generic;
                mi.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
                if (human) mi.humanDescription = new HumanDescription();   // let Unity auto-map
                mi.importBlendShapes = true;
                RemapMaterials(mi, job);
            }
            else if (a.type == "StaticMesh")
            {
                mi.userData = StaticMeshMarker;   // later reimports (Unity's own) still turn UCX_ nodes into colliders
                mi.importAnimation = false;
                mi.animationType = ModelImporterAnimationType.None;
                mi.importBlendShapes = false;
                RemapMaterials(mi, job);
            }
            else if (a.type == "AnimSequence")
            {
                mi.importAnimation = true;
                mi.materialImportMode = ModelImporterMaterialImportMode.None;
                mi.importBlendShapes = false;
                mi.animationType = human ? ModelImporterAnimationType.Human : ModelImporterAnimationType.Generic;
                var avatar = job.AvatarSource != null
                    ? AssetDatabase.LoadAllAssetsAtPath(job.AvatarSource).OfType<Avatar>().FirstOrDefault()
                    : null;
                if (avatar != null)
                {
                    // Unity caches the source avatar's skeleton in the clip's .meta and only refreshes it
                    // when sourceAvatar changes. A stale cache (e.g. taken while the mesh was still in cm)
                    // scales the hips translation away and the body sinks to the root: force a re-copy.
                    mi.sourceAvatar = null;
                    mi.avatarSetup = ModelImporterAvatarSetup.CopyFromOther;
                    mi.sourceAvatar = avatar;
                }
                else
                {
                    mi.avatarSetup = ModelImporterAvatarSetup.CreateFromThisModel;
                }
                if (!human && UsesRootMotion(a, job.Settings)) mi.motionNodeName = "root";
                mi.animationCompression = ModelImporterAnimationCompression.Optimal;
            }
        }

        /// <summary>Marks a converted static mesh's ModelImporter, so a reimport outside a conversion keeps it right.</summary>
        public const string StaticMeshMarker = "ue2unity:StaticMesh";

        /// <summary>
        /// UE simple collision arrives as UCX_<mesh>_NN nodes: turn them into convex MeshColliders. Also on any later
        /// reimport of a converted static mesh (marked in userData): otherwise the hulls come back as visible grey meshes
        /// (5_Bioms: 164k grass hulls drawn over the landscape).
        /// </summary>
        void OnPostprocessModel(GameObject root)
        {
            if (!Pending.TryGetValue(assetPath, out var job))
            {
                if (assetImporter.userData == StaticMeshMarker) ConvertCollision(root);
                return;
            }
            if (job.Asset.type == "SkeletalMesh" && job.Asset.clothSlots is { Count: > 0 })
            {
                var cloths = ClothSetup.ApplyToModel(root, slot =>
                {
                    var hit = job.Materials.FirstOrDefault(m => m.slot.slot == slot);
                    return hit.unityPath != null ? AssetDatabase.LoadAssetAtPath<Material>(hit.unityPath) : null;
                });
                if (cloths == 0) Debug.LogWarning($"[UE2Unity] {job.Asset.uePath}: cloth slots {string.Join(", ", job.Asset.clothSlots)} not found in the FBX");
            }
            if (job.Asset.type != "StaticMesh") return;
            job.Colliders = ConvertCollision(root);
        }

        static int ConvertCollision(GameObject root)
        {
            int n = 0;
            foreach (var t in root.GetComponentsInChildren<Transform>(true).Where(t => t.name.StartsWith("UCX_")).ToList())
            {
                var mf = t.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                var col = t.gameObject.AddComponent<MeshCollider>();
                col.sharedMesh = mf.sharedMesh;
                col.convex = true;
                UnityEngine.Object.DestroyImmediate(t.GetComponent<MeshRenderer>());
                UnityEngine.Object.DestroyImmediate(mf);
                n++;
            }
            return n;
        }

        void OnPreprocessAnimation()
        {
            if (!Pending.TryGetValue(assetPath, out var job) || job.Asset.type != "AnimSequence") return;
            var mi = (ModelImporter)assetImporter;
            var a = job.Asset;
            var s = job.Settings;

            var clips = mi.defaultClipAnimations;
            if (clips.Length == 0) return;
            var clip = clips[0];
            clip.name = a.name;
            clip.firstFrame = 0;
            // UE5 get_num_frames() counts frame *intervals* (length * fps), so the last key is at index "frames".
            if (a.frames > 0) clip.lastFrame = a.frames;

            var lower = a.name.ToLowerInvariant();
            clip.loopTime = LoopHints.Any(lower.Contains);
            clip.loopPose = false;

            // Rotation and height are always baked into the pose (no drifting/flying);
            // horizontal motion is either extracted as root motion or removed (in place).
            clip.lockRootRotation = true;
            // "Original" keeps directions consistent across strafes (Body Orientation drifts per clip).
            // UE characters face +Y, which lands on Unity -Z after axis conversion: turn 180° to face +Z.
            clip.keepOriginalOrientation = true;
            clip.rotationOffset = 180f;
            clip.lockRootHeightY = true;
            clip.keepOriginalPositionY = true;
            if (UsesRootMotion(a, s))
            {
                // Climbs, ledges, stairs: the root really goes up/down, so extract height too.
                if (a.rootDelta != null && a.rootDelta.Length == 3 && Mathf.Abs(a.rootDelta[2]) > VerticalRootMotionCm)
                    clip.lockRootHeightY = false;
                clip.lockRootPositionXZ = false;        // extracted: moves the GameObject when Animator.applyRootMotion
                clip.keepOriginalPositionXZ = true;
            }
            else
            {
                clip.lockRootPositionXZ = true;         // bake into pose based on center of mass => stays in place
                clip.keepOriginalPositionXZ = false;
            }

            if (s.importNotifiesAsEvents && a.notifies != null && a.length > 0)
            {
                clip.events = a.notifies
                    .Select(n => new AnimationEvent
                    {
                        functionName = "OnUENotify",
                        stringParameter = n.name,
                        time = Mathf.Clamp01(n.time / a.length),   // normalized
                    })
                    .OrderBy(e => e.time)
                    .ToArray();
            }

            // Unreal float curves (Enable_HandIK_L, Extract_Root-Loc_X...): the Animator writes them to same-named float parameters.
            if (a.curveKeys is { Count: > 0 })
                clip.curves = a.curveKeys.Where(c => !string.IsNullOrEmpty(c.name)).Select(c => CurveImporter.ClipCurve(c, a.length)).ToArray();

            mi.clipAnimations = new[] { clip };
        }

        static bool UsesRootMotion(ManifestAsset a, UE2UnitySettings s) => s.rootMotion switch
        {
            RootMotionMode.InPlace => false,
            RootMotionMode.RootMotion => true,
            _ => a.rootMoves,
        };
    }
}
