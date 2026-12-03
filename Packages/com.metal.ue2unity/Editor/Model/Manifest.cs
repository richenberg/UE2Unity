using System;
using System.Collections.Generic;

namespace UE2Unity.Editor.Model
{
    /// <summary>Mirror of manifest.json written by Tools~/ue/export.py (schema version 1).</summary>
    [Serializable]
    public sealed class Manifest
    {
        public int version;
        public string engine;
        public string project;
        public string exportedAt;
        public List<SkeletonInfo> skeletons = new();
        public List<ManifestAsset> assets = new();
    }

    [Serializable]
    public sealed class SkeletonInfo
    {
        public string path;
        public string referenceMesh;
    }

    [Serializable]
    public sealed class ManifestAsset
    {
        public string uePath;
        public string name;
        public string type;
        public string status;     // ok | skipped | error
        public string reason;
        public string hash;
        public string file;       // relative to staging dir
        public string skeleton;
        public bool isReferenceMesh;
        public string referenceMesh;

        // AnimSequence
        public float length;
        public int frames;
        public float fps;
        public bool enableRootMotion;
        public bool rootMoves;
        public float[] rootDelta;
        public List<NotifyInfo> notifies = new();
        public List<string> curves = new();

        // BlendSpace / BlendSpace1D
        public List<AxisInfo> axes = new();
        public List<BlendSampleInfo> samples = new();

        // AnimMontage
        public List<SegmentInfo> segments = new();
        public List<SectionInfo> sections = new();
    }

    [Serializable] public sealed class AxisInfo { public string name; public float min; public float max; }
    [Serializable] public sealed class BlendSampleInfo { public string anim; public float x; public float y; public float rate = 1f; }
    [Serializable] public sealed class SegmentInfo { public string slot; public string anim; public float start; public float animStart; public float animEnd; public float rate = 1f; }
    [Serializable] public sealed class SectionInfo { public string name; public float time; public string next; }

    [Serializable]
    public sealed class NotifyInfo
    {
        public string name;
        public float time;
        public float duration;
    }

    /// <summary>Per-project bookkeeping stored next to the converted assets (_ue2unity.json).</summary>
    [Serializable]
    public sealed class ConversionState
    {
        public int importerVersion;   // bumped when import rules change => everything reimports
        public List<StateEntry> entries = new();

        public StateEntry Get(string uePath) => entries.Find(e => e.uePath == uePath);

        public void Set(string uePath, string unityPath, string hash)
        {
            var e = Get(uePath);
            if (e == null) { e = new StateEntry { uePath = uePath }; entries.Add(e); }
            e.unityPath = unityPath;
            e.hash = hash;
        }
    }

    [Serializable]
    public sealed class StateEntry
    {
        public string uePath;
        public string unityPath;
        public string hash;
        public bool editedInUnity;   // never overwritten when true
    }
}
