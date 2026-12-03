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
        public static List<UnrealProjectInfo> Find(IEnumerable<string> recents, string engineOverride)
        {
            var files = new List<string>();
            var recentList = recents?.Where(File.Exists).ToList() ?? new List<string>();
            files.AddRange(recentList);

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

            return files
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
