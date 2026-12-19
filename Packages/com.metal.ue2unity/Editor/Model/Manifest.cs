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
        public List<CurveKeys> curveKeys = new();   // keys of each float curve (gameplay curves read through the Animator)

        // CurveFloat / CurveVector / CurveLinearColor
        public List<CurveTrack> curveTracks = new();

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
        public List<MatSwitch> switches = new();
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
        public List<SceneParticle> particles = new();
        public SceneEnvironment environment;
        public List<SceneLandscape> landscapes = new();

        // Material extras
        public List<ColorConst> constColors = new();
        public bool baseColorFromLandscape;                          // Base Color = landscape virtual texture, no colour parameter (grass)
        public List<string> baseColorTextures = new();               // textures sampled in the Base Color graph (default values)
        public List<LandscapeLayerInput> landscapeLayers = new();   // landscape materials: what each paint layer shows
        public bool wpo;                                            // World Position Offset connected (wind, sway)
        public List<WorldTexture> worldTextures = new();            // texture params whose UVs come from world position
        public List<string> clothSlots = new();

        // ParticleSystem (Cascade, read from its T3D text)
        public CascadeSystem cascade;
    }

    /// <summary>Float curve of an AnimSequence: times in seconds.</summary>
    [Serializable] public sealed class CurveKeys { public string name; public float[] times; public float[] values; }
    /// <summary>One FRichCurve of a curve asset.</summary>
    [Serializable] public sealed class CurveTrack { public List<CurveKey> keys = new(); }
    /// <summary>Rich curve key: interp is RCIM_Linear, RCIM_Constant or RCIM_Cubic (tangents per second, as in Unity).</summary>
    [Serializable] public sealed class CurveKey { public float t, v, @in, @out; public string interp; }

    /// <summary>Cascade system: emitters with their LOD 0 modules. See Tools~/ue/cascade.py for the layout.</summary>
    [Serializable] public sealed class CascadeSystem { public List<CascadeEmitter> emitters = new(); public float[] lodDistances; }
    [Serializable] public sealed class CascadeEmitter { public string name, kind, mesh, material; public bool enabled = true; public List<CascadeModule> modules = new(); }
    [Serializable] public sealed class CascadeModule { public string type; public bool enabled = true; public List<CascadeDist> dists = new(); public List<CascadeValue> values = new(); }
    /// <summary>Baked distribution table: op 1 = value/curve, 2/3 = random between min and max (min then max per
    /// entry); `stride` floats per value; entry i at time timeBias + i / timeScale.</summary>
    [Serializable] public sealed class CascadeDist { public string name; public int op, stride, count; public float timeScale, timeBias; public float[] values; }
    [Serializable] public sealed class CascadeValue { public string name, value; }

    /// <summary>Placed Cascade component (raw UE world transform).</summary>
    [Serializable] public sealed class SceneParticle { public string name, template; public bool autoActivate = true; public float[] pos, rot, scale; }

    [Serializable] public sealed class ColorConst { public float[] v; }

    /// <summary>One input of a LandscapeLayerBlend node: first colour (linear) and texture found upstream.</summary>
    /// <summary>A texture parameter sampled with world-position UVs; scale = first scalar on its UV chain (UE units, usually cm).</summary>
    [Serializable] public sealed class WorldTexture { public string param, scaleParam; public float scale; }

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
        public SplineMeshParams spline;          // SplineMeshComponent: bend the mesh along this curve
    }

    /// <summary>SplineMeshComponent curve in component space (UE cm). Absent when startPos is null.</summary>
    [Serializable]
    public sealed class SplineMeshParams
    {
        public float[] startPos, startTangent, endPos, endTangent, startScale, endScale, startOffset, endOffset, up;
        public float startRoll, endRoll, boundaryMin, boundaryMax;
        public string axis;
        public bool Present => startPos is { Length: 3 } && endPos is { Length: 3 };
    }

    [Serializable]
    public sealed class SceneLight
    {
        public string name, type;
        public float intensity, range, angle;
        public float[] color, pos, rot, scale;
        public bool atmosphereSun, realTimeCapture;
        public float shadowDistance = -1e9f;          // Directional: dynamic shadow distance (cm); unset in older manifests
        public int lowerHemisphere = -1;              // Sky: 1 = lower hemisphere solid colour (UE default), 0 = no, -1 = unknown
        public float[] lowerHemisphereColor;          // Sky: linear
    }

    [Serializable]
    public sealed class SceneLandscape
    {
        public string name, heightFile, material;
        public float[] min, size;
        public int heightRes, weightRes;
        public List<LandscapeLayer> layers = new();
        public List<LandscapeGrass> grass = new();
    }

    /// <summary>One input of a LandscapeGrassOutput node: the grass type and the paint layers that feed it.</summary>
    [Serializable]
    public sealed class LandscapeGrass
    {
        public string name, grassType;
        public List<string> layers = new();
        public bool autoSlope;      // an auto-landscape (slope) function sits on the weight: flat ground only
        public float contrast;      // CheapContrast on the weight (0 = none)
        public List<GrassVariety> varieties = new();
    }

    /// <summary>A Landscape Grass Type variety. Density: instances per 10 m x 10 m. Cull distances in cm.</summary>
    [Serializable]
    public sealed class GrassVariety
    {
        public string mesh;
        public float density, startCull, endCull;
        public bool uniform, randomRotation, alignToSurface, castShadow;
        public float[] scaleX, scaleY, scaleZ;
    }

    [Serializable] public sealed class LandscapeLayer { public string name, file; public float coverage; }

    /// <summary>Sky / fog settings of a level. JsonUtility fills absent objects with defaults, so check Present.</summary>
    [Serializable]
    public sealed class SceneEnvironment
    {
        public SceneAtmosphere atmosphere;
        public SceneFog fog;
        public bool volumetricClouds;
        public ScenePostProcess postProcess;
        public ExposureDefaults exposureDefaults;
        public SceneSkySphere skySphere;
    }

    /// <summary>A BP_Sky_Sphere style mesh sky: its material and the blueprint's colours (see export.py).</summary>
    [Serializable]
    public sealed class SceneSkySphere
    {
        public string material, baseMaterial;
        public List<MatTexture> textures = new();
        public List<MatScalar> scalars = new();
        public List<MatVector> vectors = new();
        public SkySphereBp bp;
        public float[] pos, rot, scale;
        public bool Present => !string.IsNullOrEmpty(baseMaterial) || !string.IsNullOrEmpty(material);
    }

    /// <summary>BP_Sky_Sphere variables. Unset numbers are -1e9, unset colours null.</summary>
    [Serializable]
    public sealed class SkySphereBp
    {
        public float[] zenithColor, horizonColor, cloudColor, overallColor;
        public float cloudSpeed = -1e9f, cloudOpacity = -1e9f, starsBrightness = -1e9f, sunBrightness = -1e9f,
                     horizonFalloff = -1e9f, sunHeight = -1e9f, colorsFromSun = -1e9f;
    }

    /// <summary>Overrides of the level-wide PostProcessVolume. Unset numbers are -1e9, unset vectors null.</summary>
    [Serializable]
    public sealed class ScenePostProcess
    {
        public bool present;
        public float priority, exposureBias = -1e9f, exposureMin = -1e9f, exposureMax = -1e9f, iso = -1e9f, shutter = -1e9f, aperture = -1e9f;
        public float vignette = -1e9f, bloom = -1e9f;
        public string exposureMethod;
        public bool physicalCamera;
        public float[] saturation, contrast, gamma, gain;
        public static bool Set(float v) => v > -1e8f;
    }

    /// <summary>Project-wide exposure defaults (r.DefaultFeature.AutoExposure*).</summary>
    [Serializable]
    public sealed class ExposureDefaults
    {
        public bool present, autoExposure = true, extendedRange = true;
        public int method;
        public float bias = 1f;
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
        // Defaults = UE defaults, so manifests exported before these existed still read right.
        public float maxOpacity = 1f, cutoffDistance;
        public float secondDensity, secondFalloff = 0.2f, secondOffset;
        public float[] directionalColor;
        public float directionalExponent = 4f, directionalStart = 10000f;
        public bool volumetric;
        public float[] volumetricAlbedo;
        public float volumetricDistance = 6000f, volumetricScattering = 0.2f;
        public bool Present => density > 0;
    }

    [Serializable] public sealed class MaterialSlot { public string slot; public string material; public string materialName; }
    [Serializable] public sealed class MatTexture { public string name; public string texture; }
    [Serializable] public sealed class MatScalar { public string name; public float value; }
    [Serializable] public sealed class MatVector { public string name; public float[] value; }
    [Serializable] public sealed class MatSwitch { public string name; public bool value; }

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
