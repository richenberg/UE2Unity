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
