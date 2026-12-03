using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// Builds Unity assets for UE assets that are compositions of animations:
    /// BlendSpace/BlendSpace1D → AnimatorController with a BlendTree,
    /// AnimMontage → .anim copy of its base clip with OnUESection events.
    /// Runs after AnimationImporter, so every referenced clip already exists.
    /// </summary>
    public static class CompositeImporter
    {
        public static void Import(IEnumerable<ManifestAsset> assets, Dictionary<string, string> unityPathOf,
            string outRoot, ConversionState state, bool rulesChanged, ImportReport report)
        {
            foreach (var a in assets)
            {
                var dst = $"{outRoot}/{a.uePath.Substring("/Game/".Length)}" + (a.type == "AnimMontage" ? ".anim" : ".controller");
                var prev = state.Get(a.uePath);
                var exists = File.Exists(dst);
                if (prev != null && prev.editedInUnity && exists) { report.Protected++; continue; }
                if (!rulesChanged && prev != null && exists && prev.hash == a.hash && !string.IsNullOrEmpty(a.hash)) { report.Unchanged++; continue; }

                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                bool ok = a.type == "AnimMontage"
                    ? BuildMontage(a, dst, unityPathOf, report)
                    : BuildBlendSpace(a, dst, unityPathOf, report);
                if (!ok) continue;
                if (exists) report.Updated++; else report.Created++;
                state.Set(a.uePath, dst, a.hash);
            }
            AssetDatabase.SaveAssets();
        }

        static AnimationClip ClipFor(string uePath, Dictionary<string, string> unityPathOf)
        {
            if (uePath == null || !unityPathOf.TryGetValue(uePath, out var p)) return null;
            return AssetDatabase.LoadAllAssetsAtPath(p).OfType<AnimationClip>().FirstOrDefault(c => !c.name.StartsWith("__preview"));
        }

        static string Param(string name) => Regex.Replace(string.IsNullOrWhiteSpace(name) ? "Param" : name, @"[^A-Za-z0-9_]", "");

        static bool BuildBlendSpace(ManifestAsset a, string dst, Dictionary<string, string> unityPathOf, ImportReport report)
        {
            if (a.axes == null || a.axes.Count == 0 || a.samples == null || a.samples.Count == 0)
            {
                report.Error($"{a.uePath}: BlendSpace sem eixos ou amostras.");
                return false;
            }

            // Recreate the controller so stale states never survive a reconversion.
            if (File.Exists(dst)) AssetDatabase.DeleteAsset(dst);
            var ctrl = AnimatorController.CreateAnimatorControllerAtPath(dst);
            var px = Param(a.axes[0].name);
            var py = a.axes.Count > 1 ? Param(a.axes[1].name) : null;
            if (py == px) py += "Y";
            ctrl.AddParameter(px, AnimatorControllerParameterType.Float);
            if (py != null) ctrl.AddParameter(py, AnimatorControllerParameterType.Float);

            var state = ctrl.CreateBlendTreeInController(a.name, out var tree, 0);
            tree.blendParameter = px;
            if (py != null)
            {
                tree.blendType = BlendTreeType.FreeformCartesian2D;
                tree.blendParameterY = py;
            }
            else
            {
                tree.blendType = BlendTreeType.Simple1D;
                tree.useAutomaticThresholds = false;
            }

            int missing = 0;
            var children = new List<ChildMotion>();
            foreach (var s in a.samples.OrderBy(s => s.x).ThenBy(s => s.y))
            {
                var clip = ClipFor(s.anim, unityPathOf);
                if (clip == null) { missing++; continue; }
                children.Add(new ChildMotion
                {
                    motion = clip,
                    threshold = s.x,
                    position = new Vector2(s.x, s.y),
                    timeScale = s.rate <= 0 ? 1f : s.rate,
                });
            }
            tree.children = children.ToArray();

            // Start parameters at a sensible default (idle): axis minimum clamped to 0.
            var ps = ctrl.parameters;
            foreach (var p in ps) p.defaultFloat = 0f;
            ctrl.parameters = ps;

            EditorUtility.SetDirty(ctrl);
            report.Info($"{a.name}: BlendTree {(py != null ? "2D" : "1D")} ({px}{(py != null ? ", " + py : "")}) com {children.Count} amostras" +
                        (missing > 0 ? $", {missing} sem clip" : "") +
                        ". Valores no mesmo espaço da Unreal (ex.: Speed em cm/s).");
            return true;
        }

        static bool BuildMontage(ManifestAsset a, string dst, Dictionary<string, string> unityPathOf, ImportReport report)
        {
            var seg = a.segments?.FirstOrDefault();
            var baseClip = ClipFor(seg?.anim, unityPathOf);
            if (baseClip == null)
            {
                report.Error($"{a.uePath}: clip base do Montage não encontrado.");
                return false;
            }
            if (a.segments.Count > 1)
                report.Info($"{a.name}: Montage com {a.segments.Count} segmentos — usando só o primeiro ({Path.GetFileName(seg.anim)}).");

            var clip = Object.Instantiate(baseClip);
            clip.name = a.name;
            var events = AnimationUtility.GetAnimationEvents(baseClip).ToList();
            foreach (var s in a.sections ?? new List<SectionInfo>())
            {
                // Montage time → time inside the base clip.
                var t = (s.time - seg.start) * Mathf.Max(0.0001f, seg.rate) + seg.animStart;
                events.Add(new AnimationEvent
                {
                    functionName = "OnUESection",
                    stringParameter = s.name,
                    time = Mathf.Clamp(t, 0f, clip.length),
                });
            }
            AnimationUtility.SetAnimationEvents(clip, events.OrderBy(e => e.time).ToArray());

            var existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(dst);
            if (existing != null)
            {
                EditorUtility.CopySerialized(clip, existing);   // keep GUID/references
                existing.name = a.name;
                EditorUtility.SetDirty(existing);
                Object.DestroyImmediate(clip);
            }
            else AssetDatabase.CreateAsset(clip, dst);
            return true;
        }
    }
}
