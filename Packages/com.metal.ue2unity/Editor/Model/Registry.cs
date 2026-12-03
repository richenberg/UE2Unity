using System;
using System.Collections.Generic;

namespace UE2Unity.Editor.Model
{
    /// <summary>Mirror of the JSON written by Tools~/ue/scan.py (schema version 1).</summary>
    [Serializable]
    public sealed class Registry
    {
        public int version;
        public string engine;
        public string project;
        public string root;
        public List<AssetEntry> assets = new();
    }

    [Serializable]
    public sealed class AssetEntry
    {
        public string path;      // /Game/Anims/A_Run
        public string name;      // A_Run
        public string type;      // AnimSequence | SkeletalMesh | ... | Other
        public string ueClass;   // raw UE class name
        public string skeleton;  // /Game/Chars/SK_Mannequin (anims, meshes)
        public List<Tag> tags = new();

        public string Tag(string key) => tags.Find(t => t.key == key)?.value;
    }

    [Serializable]
    public sealed class Tag
    {
        public string key;
        public string value;
    }
}
