using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// Unreal curve assets (CurveFloat / CurveVector / CurveLinearColor) → UECurveAsset (.asset) with one
    /// AnimationCurve per channel. Keys, tangents and interpolation modes are kept; units stay Unreal's.
    /// </summary>
    public static class CurveImporter
    {
        public static void Import(IEnumerable<ManifestAsset> assets, string outRoot, ConversionState state, bool rulesChanged, ImportReport report)
        {
            foreach (var a in assets)
            {
                var dst = $"{outRoot}/{a.uePath.Substring("/Game/".Length)}.asset";
                var prev = state.Get(a.uePath);
                var exists = File.Exists(dst);
                if (prev != null && prev.editedInUnity && exists) { report.Protected++; continue; }
                if (!rulesChanged && prev != null && exists && prev.hash == a.hash && !string.IsNullOrEmpty(a.hash)) { report.Unchanged++; continue; }
                if (a.curveTracks == null || a.curveTracks.Count == 0) { report.Error($"{a.uePath}: curve asset without curves."); continue; }

                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                var asset = AssetDatabase.LoadAssetAtPath<UECurveAsset>(dst);
                var created = asset == null;
                if (created) asset = ScriptableObject.CreateInstance<UECurveAsset>();
                asset.ueType = a.type;
                asset.curves = a.curveTracks.Select(Build).ToArray();
                if (created) AssetDatabase.CreateAsset(asset, dst);
                else EditorUtility.SetDirty(asset);
                if (exists) report.Updated++; else report.Created++;
                state.Set(a.uePath, dst, a.hash);
            }
            AssetDatabase.SaveAssets();
        }

        public static AnimationCurve Build(CurveTrack track)
        {
            var src = track.keys ?? new List<CurveKey>();
            var curve = new AnimationCurve(src.Select(k => new Keyframe(k.t, k.v, k.@in, k.@out)).ToArray());
            for (int i = 0; i < src.Count; i++)
            {
                // Unreal's interp mode belongs to the segment leaving key i.
                var mode = src[i].interp switch
                {
                    "RCIM_Constant" => AnimationUtility.TangentMode.Constant,
                    "RCIM_Linear" => AnimationUtility.TangentMode.Linear,
                    _ => AnimationUtility.TangentMode.Free,
                };
                AnimationUtility.SetKeyRightTangentMode(curve, i, mode);
                if (i + 1 < src.Count) AnimationUtility.SetKeyLeftTangentMode(curve, i + 1, mode);
            }
            return curve;
        }

        /// <summary>Float curve of an AnimSequence as a clip curve (normalized time), so the Animator writes it to a same-named parameter.</summary>
        public static ClipAnimationInfoCurve ClipCurve(CurveKeys ck, float length)
        {
            var n = Mathf.Min(ck.times?.Length ?? 0, ck.values?.Length ?? 0);
            var keys = new Keyframe[n];
            for (int i = 0; i < n; i++) keys[i] = new Keyframe(length > 0 ? Mathf.Clamp01(ck.times[i] / length) : 0f, ck.values[i]);
            var curve = new AnimationCurve(keys);
            for (int i = 0; i < n; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
            }
            return new ClipAnimationInfoCurve { name = ck.name, curve = curve };
        }
    }
}
