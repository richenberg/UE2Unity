using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace UE2Unity.Editor.Unreal
{
    /// <summary>Finds an installed Unreal Engine matching a .uproject's EngineAssociation.</summary>
    public static class UnrealLocator
    {
        // Legacy Epic Games Launcher (pre-2026).
        const string LauncherDat = @"C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat";

        // New launcher (eglv2, the one with the "Develop" tab): one JSON object per line.
        static string Eglv2Installations => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "com.epicgames.eglv2", "installations.jsonl");

        // Written by any engine that registers itself, new launcher included.
        const string InstallIni = @"C:\ProgramData\Epic\UnrealEngine\Install.ini";

        [Serializable] class UProject { public string EngineAssociation; }
        [Serializable] class LauncherList { public LauncherItem[] InstallationList; }
        [Serializable] class LauncherItem { public string InstallLocation; public string AppName; }
        [Serializable] class Eglv2Item { public string dir; public string artifactId; public bool complete; }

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

            return FromLauncherDat(assoc)
                ?? FromEglv2(assoc)
                ?? FromBuildsRegistry(assoc)
                ?? FromInstallIni(assoc);
            // Last resort: the user sets engineRootOverride in the window.
        }

        /// <summary>Legacy launcher: AppName "UE_5.4" → InstallLocation.</summary>
        static string FromLauncherDat(string assoc)
        {
            if (!File.Exists(LauncherDat)) return null;
            try
            {
                var list = JsonUtility.FromJson<LauncherList>(File.ReadAllText(LauncherDat));
                foreach (var it in list?.InstallationList ?? Array.Empty<LauncherItem>())
                    if (it.AppName == "UE_" + assoc && IsEngineRoot(it.InstallLocation))
                        return it.InstallLocation;
            }
            catch (Exception e) { Debug.LogWarning($"[UE2Unity] Could not parse {LauncherDat}: {e.Message}"); }
            return null;
        }

        /// <summary>New launcher: one JSON line per install, artifactId "UE_5.8" → dir.</summary>
        static string FromEglv2(string assoc)
        {
            var path = Eglv2Installations;
            if (!File.Exists(path)) return null;
            try
            {
                // Copied first: the launcher may be writing to it.
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs))
                    text = sr.ReadToEnd();

                string versionMatch = null;
                foreach (var line in text.Split('\n'))
                {
                    var l = line.Trim();
                    if (l.Length == 0 || l[0] != '{') continue;
                    Eglv2Item it;
                    try { it = JsonUtility.FromJson<Eglv2Item>(l); } catch { continue; }
                    if (it == null || !it.complete || !IsEngineRoot(it.dir)) continue;

                    // "UE_5.8" is the engine itself; QuixelBridge_5.8 and the like share the dir.
                    if (it.artifactId == "UE_" + assoc) return it.dir;
                    if (versionMatch == null && EngineVersionOf(it.dir) == assoc) versionMatch = it.dir;
                }
                return versionMatch;
            }
            catch (Exception e) { Debug.LogWarning($"[UE2Unity] Could not parse {path}: {e.Message}"); }
            return null;
        }

        /// <summary>
        /// HKCU\SOFTWARE\Epic Games\Unreal Engine\Builds: "5.8" or a source build's GUID → path.
        /// Read through reg.exe: Microsoft.Win32.Registry is missing from the .NET Standard profile.
        /// </summary>
        static string FromBuildsRegistry(string assoc)
        {
            foreach (var kv in BuildsKey)
                if (SameAssoc(kv.Key, assoc) && IsEngineRoot(kv.Value))
                    return kv.Value;
            return null;
        }

        static Dictionary<string, string> _buildsKey;
        static Dictionary<string, string> BuildsKey => _buildsKey ?? (_buildsKey = ReadBuildsKey());

        static Dictionary<string, string> ReadBuildsKey()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
#if UNITY_EDITOR_WIN
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("reg.exe",
                    "query \"HKCU\\SOFTWARE\\Epic Games\\Unreal Engine\\Builds\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    var outp = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    // "    5.8    REG_SZ    E:\Games\UE_5.8"
                    foreach (var line in outp.Split('\n'))
                    {
                        var i = line.IndexOf("REG_SZ", StringComparison.Ordinal);
                        if (i < 0) continue;
                        var name = line.Substring(0, i).Trim();
                        var dir = line.Substring(i + "REG_SZ".Length).Trim();
                        if (name.Length > 0 && dir.Length > 0) map[name] = dir;
                    }
                }
            }
            catch { /* no reg.exe, or the key does not exist: the other sources still apply. */ }
#endif
            return map;
        }

        /// <summary>Install.ini [Installations]: GUID=path, one line per registered engine.</summary>
        static string FromInstallIni(string assoc)
        {
            if (!File.Exists(InstallIni)) return null;
            try
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string versionMatch = null;
                foreach (var line in File.ReadAllLines(InstallIni))
                {
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var id = line.Substring(0, eq).Trim();
                    var dir = line.Substring(eq + 1).Trim();
                    if (!IsEngineRoot(dir)) continue;

                    if (SameAssoc(id, assoc)) return dir;
                    if (versionMatch == null && seen.Add(dir) && EngineVersionOf(dir) == assoc) versionMatch = dir;
                }
                return versionMatch;
            }
            catch (Exception e) { Debug.LogWarning($"[UE2Unity] Could not parse {InstallIni}: {e.Message}"); }
            return null;
        }

        /// <summary>"MAJOR.MINOR" from Engine/Build/Build.version, or null.</summary>
        static string EngineVersionOf(string root)
        {
            try
            {
                var f = Path.Combine(root, "Engine", "Build", "Build.version");
                if (!File.Exists(f)) return null;
                var v = JsonUtility.FromJson<BuildVersion>(File.ReadAllText(f));
                return v == null || v.MajorVersion == 0 ? null : $"{v.MajorVersion}.{v.MinorVersion}";
            }
            catch { return null; }
        }

        [Serializable] class BuildVersion { public int MajorVersion; public int MinorVersion; }

        /// <summary>Engine associations are versions ("5.8") or GUIDs, braced or not.</summary>
        static bool SameAssoc(string a, string b) =>
            string.Equals(a?.Trim('{', '}'), b?.Trim('{', '}'), StringComparison.OrdinalIgnoreCase);

        public static string EditorCmdPath(string engineRoot) =>
            Path.Combine(engineRoot, "Engine", "Binaries", "Win64", "UnrealEditor-Cmd.exe");

        static bool IsEngineRoot(string root) =>
            !string.IsNullOrEmpty(root) && File.Exists(EditorCmdPath(root));
    }
}
