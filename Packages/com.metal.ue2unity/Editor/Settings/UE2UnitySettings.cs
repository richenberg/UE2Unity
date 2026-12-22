using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Settings
{
    public enum RigMode { Humanoid, Generic }

    public enum RootMotionMode { Auto, InPlace, RootMotion }

    /// <summary>Per-user, per-project settings (stored in UserSettings/, not versioned).</summary>
    [FilePath("UserSettings/UE2UnitySettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed class UE2UnitySettings : ScriptableSingleton<UE2UnitySettings>
    {
        [Tooltip("Absolute path to the .uproject to convert from.")]
        public string uprojectPath = "";

        public List<string> recentProjects = new();

        [Tooltip("Optional override for the engine root (folder containing Engine/). Empty = auto-detect.")]
        public string engineRootOverride = "";

        [Tooltip("Output root inside Assets/.")]
        public string outputRoot = "Assets/UE2Unity";

        public RigMode defaultRig = RigMode.Humanoid;
        public RootMotionMode rootMotion = RootMotionMode.Auto;
        public bool includeDependencies = true;
        public bool importNotifiesAsEvents = true;
        public bool tintMaskShader = true;   // tint-mask materials: UE2Unity/TintMask shader (false = bake into albedo)
        // Optional project shader for materials that move or are world-projected in UE (World Position Offset wind,
        // world-aligned UVs). Empty = everything stays URP Lit. The shader must follow the property contract in
        // docs/05-pipeline-materiais.md (_Triplanar/_WorldScale, _Wind/_WindStrength/_WindHeight/_RustleStrength, ...).
        public string stylizedShader = "";

        // UE lights the scene with the sky as captured with the level around it (mountains, terrain) and occluded by
        // Lumen / distance-field AO under trees and in valleys. Unity's ambient sees only the bare skybox, so it is
        // scaled by this factor (0-1). 0.45 matched the Dreamscape DemoMap side by side.
        [Range(0f, 1f)] public float skyOcclusion = 0.45f;

        // Plant masters blend into the landscape colour over a short skirt at the foot of the plant ("Virtual Texture
        // Coverage"), not over the whole plant: a 90 cm flower whose petals took the ground colour reads as bare
        // grass. Height (m) above the pivot over which that blend fades out. 0.15 matched the Dreamscape DemoMap
        // (flowers and weeds visible, foot still merged with the ground).
        [Range(0.01f, 1f)] public float plantBlendHeight = 0.15f;

        public void SetProject(string path)
        {
            uprojectPath = path;
            recentProjects.Remove(path);
            recentProjects.Insert(0, path);
            if (recentProjects.Count > 8) recentProjects.RemoveAt(recentProjects.Count - 1);
            Save();
        }

        public void Save() => Save(true);
    }
}
