using System;
using System.IO;
using UnityEngine;

namespace UE2Unity.Editor.Unreal
{
    /// <summary>Finds an installed Unreal Engine matching a .uproject's EngineAssociation.</summary>
    public static class UnrealLocator
    {
        const string LauncherDat = @"C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat";

        [Serializable] class UProject { public string EngineAssociation; }
        [Serializable] class LauncherList { public LauncherItem[] InstallationList; }
        [Serializable] class LauncherItem { public string InstallLocation; public string AppName; }

        public static string ReadEngineAssociation(string uprojectPath)
        {
            if (string.IsNullOrEmpty(uprojectPath) || !File.Exists(uprojectPath)) return null;
            try { return JsonUtility.FromJson<UProject>(File.ReadAllText(uprojectPath))?.EngineAssociation; }
            catch { return null; }
        }

        /// <summary>Returns the engine root (folder containing Engine/) or null.</summary>
        public static string FindEngineRoot(string uprojectPath, string overrideRoot = null)
        {
            if (IsEngineRoot(overrideRoot)) return overrideRoot;

            var assoc = ReadEngineAssociation(uprojectPath);
            if (string.IsNullOrEmpty(assoc)) return null;

            // 1. Epic launcher installs ("UE_5.8")
            if (File.Exists(LauncherDat))
            {
                try
                {
                    var list = JsonUtility.FromJson<LauncherList>(File.ReadAllText(LauncherDat));
                    foreach (var it in list?.InstallationList ?? Array.Empty<LauncherItem>())
                        if (it.AppName == "UE_" + assoc && IsEngineRoot(it.InstallLocation))
                            return it.InstallLocation;
                }
                catch (Exception e) { Debug.LogWarning($"[UE2Unity] Could not parse {LauncherDat}: {e.Message}"); }
            }

            // 2. Fallback: user sets engineRootOverride in the window.
            return null;
        }

        public static string EditorCmdPath(string engineRoot) =>
            Path.Combine(engineRoot, "Engine", "Binaries", "Win64", "UnrealEditor-Cmd.exe");

        static bool IsEngineRoot(string root) =>
            !string.IsNullOrEmpty(root) && File.Exists(EditorCmdPath(root));
    }
}
