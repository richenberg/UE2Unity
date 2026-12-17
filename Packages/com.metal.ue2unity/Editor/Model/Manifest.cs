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

        // StaticMesh / SkeletalMesh
        public List<MaterialSlot> materials = new();

        // Material / MaterialInstanceConstant
        public List<MatTexture> textures = new();
        public List<MatScalar> scalars = new();
        public List<MatVector> vectors = new();
        public string blendMode;
        public bool twoSided;
        public string parent;

        // Texture2D
        public bool srgb = true;
        public bool isNormalMap;

        // World
        public List<SceneActor> actors = new();
        public List<SceneLight> lights = new();
        public List<SceneText> texts = new();
        public SceneEnvironment environment;
        public List<SceneLandscape> landscapes = new();

        // Material extras
        public List<ColorConst> constColors = new();
        public List<LandscapeLayerInput> landscapeLayers = new();   // landscape materials: what each paint layer shows
        public List<string> clothSlots = new();
    }

    [Serializable] public sealed class ColorConst { public float[] v; }

    /// <summary>One input of a LandscapeLayerBlend node: first colour (linear) and texture found upstream.</summary>
    [Serializable] public sealed class LandscapeLayerInput { public string name, texture, param; public float[] color; }

    [Serializable]
    public sealed class SceneText
    {
        public string name, text, align;
        public float size;
        public float[] color, pos, rot, scale;
    }

    /// <summary>Transforms are raw UE world space (cm, Z-up); SceneImporter converts them.</summary>
    [Serializable]
    public sealed class SceneActor
    {
        public string name, mesh, meshType;
        public List<string> materials = new();   // per-slot overrides, "" = mesh default
        public float[] pos, rot, scale, boundsCenter;
    }

    [Serializable]
    public sealed class SceneLight
    {
        public string name, type;
        public float intensity, range, angle;
        public float[] color, pos, rot, scale;
        public bool atmosphereSun, realTimeCapture;
    }

    [Serializable]
    public sealed class SceneLandscape
    {
        public string name, heightFile, material;
        public float[] min, size;
        public int heightRes, weightRes;
        public List<LandscapeLayer> layers = new();
    }

    [Serializable] public sealed class LandscapeLayer { public string name, file; public float coverage; }

    /// <summary>Sky / fog settings of a level. JsonUtility fills absent objects with defaults, so check Present.</summary>
    [Serializable]
    public sealed class SceneEnvironment
    {
        public SceneAtmosphere atmosphere;
        public SceneFog fog;
        public bool volumetricClouds;
    }

    [Serializable]
    public sealed class SceneAtmosphere
    {
        public float rayleighScale, rayleighHeightKm, mieScale, mieAbsorptionScale, mieHeightKm, mieAnisotropy, heightKm;
        public float[] rayleigh, groundAlbedo;
        public bool Present => rayleighScale > 0;
    }

    [Serializable]
    public sealed class SceneFog
    {
        public float density, heightFalloff, startDistance, height;
        public float[] color;
        public bool Present => density > 0;
    }

    [Serializable] public sealed class MaterialSlot { public string slot; public string material; public string materialName; }
    [Serializable] public sealed class MatTexture { public string name; public string texture; }
    [Serializable] public sealed class MatScalar { public string name; public float value; }
    [Serializable] public sealed class MatVector { public string name; public float[] value; }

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
