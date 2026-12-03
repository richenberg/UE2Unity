using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UE2Unity.Editor.Unreal
{
    public sealed class UnrealProjectInfo
    {
        public string Path;
        public string Name;
        public string EngineAssociation;
        public string EngineRoot;   // null when not installed
        public DateTime LastModified;
        public bool EngineFound => EngineRoot != null;
    }

    /// <summary>Discovers .uproject files: recents + "Unreal Projects" folders + siblings of recents.</summary>
    public static class ProjectFinder
    {
        /// <summary>
        /// Projects Unreal itself lists as recent (Project Browser), for every installed version:
        /// %LOCALAPPDATA%\UnrealEngine\&lt;ver&gt;\Saved\Config\WindowsEditor\EditorSettings.ini
        /// </summary>
        public static IEnumerable<string> UnrealRecents()
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnrealEngine");
            if (!Directory.Exists(root)) yield break;
            foreach (var ver in Directory.GetDirectories(root))
            {
                var ini = Path.Combine(ver, "Saved", "Config", "WindowsEditor", "EditorSettings.ini");
                if (!File.Exists(ini)) continue;
                string[] lines;
                try { lines = File.ReadAllLines(ini); } catch { continue; }
                foreach (var l in lines)
                {
                    if (!l.StartsWith("RecentlyOpenedProjectFiles=")) continue;
                    var i = l.IndexOf("ProjectName=\"", StringComparison.Ordinal);
                    if (i < 0) continue;
                    i += "ProjectName=\"".Length;
                    var j = l.IndexOf('"', i);
                    if (j > i) yield return l.Substring(i, j - i).Replace('/', Path.DirectorySeparatorChar);
                }
            }
        }

        public static List<UnrealProjectInfo> Find(IEnumerable<string> recents, string engineOverride)
        {
            var files = new List<string>();
            var recentList = recents?.Where(File.Exists).ToList() ?? new List<string>();
            files.AddRange(recentList);

            files.AddRange(UnrealRecents());

            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(docs)) roots.Add(Path.Combine(docs, "Unreal Projects"));
            foreach (var r in recentList)
            {
                var parent = Directory.GetParent(Path.GetDirectoryName(r))?.FullName;
                if (parent != null) roots.Add(parent);
            }

            foreach (var root in roots.Where(Directory.Exists))
            {
                try
                {
                    foreach (var dir in Directory.GetDirectories(root))
                        files.AddRange(Directory.GetFiles(dir, "*.uproject"));
                }
                catch { /* unreadable folder */ }
            }

            foreach (var r in files.ToList())
            {
                var parent = Directory.GetParent(Path.GetDirectoryName(r) ?? "")?.FullName;
                if (parent == null || !roots.Add(parent) || !Directory.Exists(parent)) continue;
                try { foreach (var dir in Directory.GetDirectories(parent)) files.AddRange(Directory.GetFiles(dir, "*.uproject")); }
                catch { /* unreadable folder */ }
            }

            return files
                .Where(File.Exists)
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(p => new UnrealProjectInfo
                {
                    Path = p,
                    Name = System.IO.Path.GetFileNameWithoutExtension(p),
                    EngineAssociation = UnrealLocator.ReadEngineAssociation(p),
                    EngineRoot = UnrealLocator.FindEngineRoot(p, engineOverride),
                    LastModified = File.GetLastWriteTime(p),
                })
                // recents first (in their order), then most recently modified
                .OrderBy(i => { var k = recentList.FindIndex(r => string.Equals(Path.GetFullPath(r), i.Path, StringComparison.OrdinalIgnoreCase)); return k < 0 ? int.MaxValue : k; })
                .ThenByDescending(i => i.LastModified)
                .ToList();
        }
    }
}
