using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Settings
{
    /// <summary>Per-user, per-project settings (stored in UserSettings/, not versioned).</summary>
    [FilePath("UserSettings/UE2UnitySettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed class UE2UnitySettings : ScriptableSingleton<UE2UnitySettings>
    {
        [Tooltip("Absolute path to the .uproject to convert from.")]
        public string uprojectPath = "";

        [Tooltip("Optional override for the engine root (folder containing Engine/). Empty = auto-detect.")]
        public string engineRootOverride = "";

        [Tooltip("Output root inside Assets/.")]
        public string outputRoot = "Assets/UE2Unity";

        public void Save() => Save(true);
    }
}
