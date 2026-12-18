using System.Collections.Generic;
using System.IO;
using System.Linq;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// Cascade particle systems -> prefabs with one Unity ParticleSystem per emitter (LOD 0).
    /// The export reads each system from its T3D text (Tools~/ue/cascade.py): modules plus the baked distribution
    /// tables. Units: UE cm -> m, axes as SceneImporter (Unity = x, z, -y). Rotations in UE are in turns.
    /// Translated: Required (material, duration, loops, local space, sub images, alignment, sorting), Spawn (rate,
    /// bursts), Lifetime (0 = forever), Size, SizeMultiplyLife, Color, ColorOverLife, Velocity, VelocityOverLifetime,
    /// Acceleration, AccelerationDrag, Rotation, RotationRate, MeshRotation, MeshRotationRate, Location, sphere and
    /// cylinder locations, LocationEmitter (copies the other emitter's shape), Orbit (as gentle noise), SubUV,
    /// Collision, TypeDataMesh. Skipped (reported): AttractorPoint and anything else.
    /// Materials: one per emitter with UE2Unity/Particle (texture from the UE material, lit when the UE material has
    /// a base colour, glow otherwise; wing flap when the material moves its vertices with a "UV" mask).
    /// </summary>
    public static class ParticleImporter
    {
        const float Cm = 0.01f;
        const float Turn = Mathf.PI * 2f;
        const float Forever = 100000f;

        public static void Import(List<ManifestAsset> systems, Dictionary<string, ManifestAsset> byPath,
            Dictionary<string, string> unityPathOf, string outRoot, ImportReport report)
        {
            var shader = Shader.Find("UE2Unity/Particle");
            if (shader == null) { report.Error("UE2Unity/Particle shader not found; particles skipped."); return; }
            foreach (var sys in systems)
            {
                if (sys.cascade?.emitters == null || sys.cascade.emitters.Count == 0) continue;
                var dst = $"{outRoot}/{sys.uePath.Substring("/Game/".Length)}.prefab";
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                var matDir = dst.Substring(0, dst.Length - ".prefab".Length) + "_Materials";
                var root = new GameObject(sys.name);
                var skipped = new HashSet<string>();
                try
                {
                    int i = 0;
                    foreach (var e in sys.cascade.emitters)
                    {
                        var go = new GameObject(string.IsNullOrEmpty(e.name) || e.name.StartsWith("Particle") ? $"Emitter {i}" : e.name);
                        go.transform.SetParent(root.transform, false);
                        Build(go, e, sys.cascade, byPath, unityPathOf, shader, $"{matDir}/{sys.name}_{i}.mat", skipped);
                        if (!e.enabled) go.SetActive(false);
                        i++;
                    }
                    PrefabUtility.SaveAsPrefabAsset(root, dst);
                    unityPathOf[sys.uePath] = dst;
                    report.Info($"{sys.name}: {sys.cascade.emitters.Count} emitter(s) -> ParticleSystem" +
                                (skipped.Count > 0 ? $" (not converted: {string.Join(", ", skipped)})" : ""));
                }
                catch (System.Exception ex) { report.Error($"{sys.uePath}: {ex.Message}"); }
                finally { Object.DestroyImmediate(root); }
            }
        }

        // ---------- module / value lookup ----------

        static CascadeModule M(CascadeEmitter e, string type) => e.modules.LastOrDefault(m => m.enabled && m.type == type);
        static CascadeDist D(CascadeModule m, string name) => m?.dists.FirstOrDefault(d => d.name == name);
        static string V(CascadeModule m, string name, string def = null) => m?.values.FirstOrDefault(v => v.name == name)?.value ?? def;
        static float F(CascadeModule m, string name, float def) => float.TryParse(V(m, name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : def;
        static bool B(CascadeModule m, string name, bool def) => V(m, name) is { } s ? s == "True" : def;

        static bool Random(CascadeDist d) => d != null && d.op >= 2;
        static int Stride(CascadeDist d) => Mathf.Max(1, d.stride);
        /// <summary>Component c of entry i (max = second value of a random pair).</summary>
        static float Val(CascadeDist d, int i, int c, bool max = false)
        {
            if (d?.values == null || d.values.Length == 0) return 0f;
            int s = Stride(d), per = Random(d) ? s * 2 : s;
            int idx = i * per + (max && Random(d) ? s : 0) + Mathf.Min(c, s - 1);
            return idx < d.values.Length ? d.values[idx] : 0f;
        }
        static float TimeOf(CascadeDist d, int i) => d.timeScale > 0 ? d.timeBias + i / d.timeScale : 0f;
        static float Mean(CascadeDist d, int c) => d == null ? 0f : (Val(d, 0, c) + Val(d, 0, c, true)) * 0.5f;

        /// <summary>Scalar curve from component c, times k. Life curves: time is already 0..1; emitter curves
        /// divide by `timeNorm` (the duration).</summary>
        static ParticleSystem.MinMaxCurve Curve(CascadeDist d, int c, float k, float timeNorm = 1f)
        {
            if (d == null) return new ParticleSystem.MinMaxCurve(0f);
            int n = Mathf.Max(1, d.count);
            if (n == 1)
                return Random(d) ? new ParticleSystem.MinMaxCurve(Val(d, 0, c) * k, Val(d, 0, c, true) * k) : new ParticleSystem.MinMaxCurve(Val(d, 0, c) * k);
            AnimationCurve Make(bool max, out float peak)
            {
                peak = 0f;
                for (int i = 0; i < n; i++) peak = Mathf.Max(peak, Mathf.Abs(Val(d, i, c, max) * k));
                var ac = new AnimationCurve();
                float scale = peak > 0 ? 1f / peak : 1f;
                for (int i = 0; i < n; i++) ac.AddKey(new Keyframe(Mathf.Clamp01(TimeOf(d, i) / Mathf.Max(timeNorm, 1e-4f)), Val(d, i, c, max) * k * scale));
                for (int i = 0; i < ac.length; i++) AnimationUtility.SetKeyLeftTangentMode(ac, i, AnimationUtility.TangentMode.Linear);
                for (int i = 0; i < ac.length; i++) AnimationUtility.SetKeyRightTangentMode(ac, i, AnimationUtility.TangentMode.Linear);
                return ac;
            }
            var a = Make(false, out var pa);
            if (!Random(d)) return new ParticleSystem.MinMaxCurve(pa > 0 ? pa : 1f, a);
            var b = Make(true, out var pb);
            var p = Mathf.Max(pa, pb);
            // TwoCurves share one multiplier: rebuild with the common peak.
            a = Rescale(a, pa, p); b = Rescale(b, pb, p);
            return new ParticleSystem.MinMaxCurve(p > 0 ? p : 1f, a, b);
        }

        static AnimationCurve Rescale(AnimationCurve c, float from, float to)
        {
            if (from <= 0 || to <= 0) return c;
            var keys = c.keys;
            for (int i = 0; i < keys.Length; i++) keys[i].value *= from / to;
            return new AnimationCurve(keys);
        }

        /// <summary>UE vector component for Unity axis u (Unity = x, z, -y). sign=false for scales.</summary>
        static int UeAxis(int u) => u == 0 ? 0 : u == 1 ? 2 : 1;
        static float Sign(int u, bool signed) => signed && u == 2 ? -1f : 1f;

        /// <summary>First entry of a vector distribution as three Unity curves in the same mode (constant or
        /// random between two), as the Velocity / Force modules require.</summary>
        static ParticleSystem.MinMaxCurve[] Vec(CascadeDist d, float k, bool signed)
        {
            var r = new ParticleSystem.MinMaxCurve[3];
            for (int u = 0; u < 3; u++)
            {
                float s = Sign(u, signed) * k;
                int a = UeAxis(u);
                r[u] = d == null ? new ParticleSystem.MinMaxCurve(0f)
                    : Random(d) ? new ParticleSystem.MinMaxCurve(Val(d, 0, a) * s, Val(d, 0, a, true) * s)
                    : new ParticleSystem.MinMaxCurve(Val(d, 0, a) * s);
            }
            return r;
        }

        static bool IsZero(CascadeDist d) => d?.values == null || d.values.All(v => Mathf.Abs(v) < 1e-6f);

        // ---------- emitter ----------

        static void Build(GameObject go, CascadeEmitter e, CascadeSystem sys, Dictionary<string, ManifestAsset> byPath,
            Dictionary<string, string> unityPathOf, Shader shader, string matPath, HashSet<string> skipped)
        {
            var ps = go.AddComponent<ParticleSystem>();
            var r = go.GetComponent<ParticleSystemRenderer>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            var req = M(e, "Required");
            var main = ps.main;
            float duration = Mathf.Max(0.05f, F(req, "EmitterDuration", 1f));
            int loops = (int)F(req, "EmitterLoops", 0f);
            main.duration = duration;
            main.loop = loops == 0;
            main.startDelay = F(req, "EmitterDelay", 0f);
            main.simulationSpace = B(req, "bUseLocalSpace", false) ? ParticleSystemSimulationSpace.Local : ParticleSystemSimulationSpace.World;
            main.scalingMode = ParticleSystemScalingMode.Hierarchy;
            main.startSpeed = 0f;
            main.gravityModifier = 0f;
            main.playOnAwake = true;

            // Lifetime (0 in Cascade = lives forever)
            var life = D(M(e, "Lifetime"), "Lifetime");
            bool forever = life == null || IsZero(life);
            main.startLifetime = forever ? new ParticleSystem.MinMaxCurve(Forever) : Curve(life, 0, 1f);
            float lifeMax = forever ? Forever : Mathf.Max(Val(life, 0, 0), Val(life, 0, 0, true));

            // Spawn
            var spawn = M(e, "Spawn");
            var em = ps.emission;
            float rateScale = Mean(D(spawn, "RateScale"), 0);
            if (D(spawn, "RateScale") == null) rateScale = 1f;
            var rate = D(spawn, "Rate");
            em.rateOverTime = rate == null ? new ParticleSystem.MinMaxCurve(0f) : Curve(rate, 0, rateScale, duration);
            float burstScale = D(spawn, "BurstScale") == null ? 1f : Mean(D(spawn, "BurstScale"), 0);
            var bursts = new List<ParticleSystem.Burst>();
            int burstTotal = 0;
            for (int b = 0; b < 16; b++)
            {
                var cs = V(spawn, $"BurstList({b}).Count");
                if (cs == null) break;
                int count = Mathf.RoundToInt(F(spawn, $"BurstList({b}).Count", 0) * burstScale);
                int low = Mathf.RoundToInt(F(spawn, $"BurstList({b}).CountLow", -1) * burstScale);
                float t = F(spawn, $"BurstList({b}).Time", 0f) * duration;
                var burst = low >= 0 ? new ParticleSystem.Burst(t, (short)low, (short)count) : new ParticleSystem.Burst(t, (short)count);
                if (loops > 1) { burst.cycleCount = loops; burst.repeatInterval = duration; }
                bursts.Add(burst);
                burstTotal += count * Mathf.Max(1, loops);
            }
            em.SetBursts(bursts.ToArray());
            if (loops > 1) main.duration = duration * loops;
            float rateMax = rate == null ? 0f : rate.values.Select(Mathf.Abs).DefaultIfEmpty(0).Max() * rateScale;
            main.maxParticles = Mathf.Clamp(Mathf.CeilToInt(rateMax * Mathf.Min(lifeMax, 60f) * 1.2f) + burstTotal * (forever ? 1 : 2) + 4, 4, 5000);

            bool mesh = e.kind == "mesh";

            // Size
            var size = D(M(e, "Size"), "StartSize");
            var align = V(req, "ScreenAlignment", "PSA_Square");
            bool rect = align == "PSA_Rectangle" || align == "PSA_Velocity";
            float sizeK = mesh ? 1f : Cm;
            if (size != null)
            {
                bool uniform = !mesh && !rect;
                if (mesh)
                {
                    bool same = Val(size, 0, 0) == Val(size, 0, 1) && Val(size, 0, 1) == Val(size, 0, 2) && Val(size, 0, 0, true) == Val(size, 0, 1, true) && Val(size, 0, 1, true) == Val(size, 0, 2, true);
                    uniform = same;
                }
                if (uniform) { main.startSize3D = false; main.startSize = Curve(size, 0, sizeK); }
                else
                {
                    main.startSize3D = true;
                    if (mesh)
                    {
                        main.startSizeX = Curve(size, 0, sizeK); main.startSizeY = Curve(size, 2, sizeK); main.startSizeZ = Curve(size, 1, sizeK);
                    }
                    else
                    {
                        main.startSizeX = Curve(size, 0, sizeK); main.startSizeY = Curve(size, 1, sizeK); main.startSizeZ = 1f;
                    }
                }
            }
            else main.startSize = mesh ? 1f : 0.01f;   // Cascade default 1 uu
            var sml = D(M(e, "SizeMultiplyLife"), "LifeMultiplier");
            if (sml != null)
            {
                var sol = ps.sizeOverLifetime;
                sol.enabled = true;
                if (main.startSize3D)
                {
                    sol.separateAxes = true;
                    if (mesh) { sol.x = Curve(sml, 0, 1f); sol.y = Curve(sml, 2, 1f); sol.z = Curve(sml, 1, 1f); }
                    else { sol.x = Curve(sml, 0, 1f); sol.y = Curve(sml, 1, 1f); sol.z = 1f; }
                }
                else sol.size = Curve(sml, 0, 1f);
            }

            // Colour (ColorOverLife overrides the start colour each frame in Cascade)
            float hdr = 1f;
            var col = M(e, "ColorOverLife");
            var cStart = M(e, "Color");
            var colD = D(col, "ColorOverLife") ?? D(cStart, "StartColor");
            var alphaD = D(col, "AlphaOverLife") ?? D(cStart, "StartAlpha");
            if (colD != null || alphaD != null)
            {
                hdr = Mathf.Max(1f, colD?.values?.DefaultIfEmpty(0).Max() ?? 1f);
                bool overLife = (colD?.count ?? 1) > 1 || (alphaD?.count ?? 1) > 1;
                if (!overLife || col == null)
                    main.startColor = StartColor(colD, alphaD, hdr);
                else
                {
                    main.startColor = Color.white;
                    var cl = ps.colorOverLifetime;
                    cl.enabled = true;
                    cl.color = new ParticleSystem.MinMaxGradient(Gradient(colD, alphaD, hdr));
                }
            }

            // Velocity
            var vel = M(e, "Velocity");
            var accel = M(e, "Acceleration");
            if (vel != null)
            {
                var v = Vec(D(vel, "StartVelocity"), Cm, true);
                var vol = ps.velocityOverLifetime;
                vol.enabled = true;
                vol.space = B(vel, "bInWorldSpace", false) ? ParticleSystemSimulationSpace.World : ParticleSystemSimulationSpace.Local;
                vol.x = v[0]; vol.y = v[1]; vol.z = v[2];
                var radial = D(vel, "StartVelocityRadial");
                if (!IsZero(radial)) vol.radial = Curve(radial, 0, Cm);
                var vlife = D(M(e, "VelocityOverLifetime"), "VelOverLife");
                if (vlife != null) vol.speedModifier = Curve(vlife, 0, 1f);
            }
            if (accel != null)
            {
                var a = Vec(D(accel, "Acceleration"), Cm, true);
                var f = ps.forceOverLifetime;
                f.enabled = true;
                f.space = B(accel, "bAlwaysInWorldSpace", false) ? ParticleSystemSimulationSpace.World : ParticleSystemSimulationSpace.Local;
                f.x = a[0]; f.y = a[1]; f.z = a[2];
                f.randomized = false;
            }
            var drag = D(M(e, "AccelerationDrag"), "DragCoefficientRaw") ?? D(M(e, "AccelerationDrag"), "DragCoefficient");
            if (drag != null)
            {
                var lv = ps.limitVelocityOverLifetime;
                lv.enabled = true;
                lv.limit = 10000f;
                lv.dampen = 0f;
                lv.drag = Curve(drag, 0, 1f);
                lv.multiplyDragByParticleSize = false;
                lv.multiplyDragByParticleVelocity = false;
            }

            // Rotation
            var rot = D(M(e, "Rotation"), "StartRotation");
            var mrot = D(M(e, "MeshRotation"), "StartRotation");
            if (mesh && mrot != null)
            {
                main.startRotation3D = true;
                main.startRotationX = Curve(mrot, 0, Turn); main.startRotationY = Curve(mrot, 2, Turn); main.startRotationZ = Curve(mrot, 1, -Turn);
            }
            else if (rot != null) main.startRotation = Curve(rot, 0, Turn);
            var rrate = D(M(e, "RotationRate"), "StartRotationRate");
            var mrrate = D(M(e, "MeshRotationRate"), "StartRotationRate");
            if (mesh && mrrate != null)
            {
                var rl = ps.rotationOverLifetime;
                rl.enabled = true;
                rl.separateAxes = true;
                var m3 = Vec(mrrate, Turn, true);
                rl.x = m3[0]; rl.y = m3[1]; rl.z = m3[2];
            }
            else if (rrate != null)
            {
                var rl = ps.rotationOverLifetime;
                rl.enabled = true;
                rl.z = Curve(rrate, 0, Turn);
            }

            // Location
            var shape = ps.shape;
            shape.enabled = false;
            var locEm = M(e, "LocationEmitter");
            var src = e;
            if (locEm != null)
            {
                var other = sys.emitters.FirstOrDefault(x => x != e && x.name == V(locEm, "EmitterName"));
                if (other != null) src = other;
            }
            ApplyLocation(ps, src, main.startSize3D ? Val(size, 0, 0) * sizeK : 0f);

            // Orbit: Cascade draws the particle on a small circle around its real position; a gentle noise gives the
            // same hovering look (butterflies, flies).
            var orbit = M(e, "Orbit");
            if (orbit != null)
            {
                var off = D(orbit, "OffsetAmount");
                var rr = D(orbit, "RotationRateAmount");
                float radius = 0f, turns = 0f;
                for (int c = 0; c < 3; c++) { radius = Mathf.Max(radius, Mathf.Abs(Mean(off, c))); turns = Mathf.Max(turns, Mathf.Abs(Mean(rr, c))); }
                if (radius > 0 && turns > 0)
                {
                    var n = ps.noise;
                    n.enabled = true;
                    n.strength = radius * Cm * Turn * turns;
                    n.frequency = Mathf.Clamp(turns, 0.05f, 2f);
                    n.scrollSpeed = turns;
                    n.damping = true;
                    n.quality = ParticleSystemNoiseQuality.Medium;
                }
            }

            // Sub images
            int tilesX = (int)F(req, "SubImages_Horizontal", 1), tilesY = (int)F(req, "SubImages_Vertical", 1);
            var interp = V(req, "InterpolationMethod", "PSUVIM_None");
            if (tilesX * tilesY > 1)
            {
                var ts = ps.textureSheetAnimation;
                ts.enabled = true;
                ts.numTilesX = tilesX; ts.numTilesY = tilesY;
                ts.animation = ParticleSystemAnimationType.WholeSheet;
                int frames = tilesX * tilesY;
                var idx = D(M(e, "SubUV"), "SubImageIndex");
                if (interp.StartsWith("PSUVIM_Random"))
                {
                    ts.frameOverTime = new ParticleSystem.MinMaxCurve(0f);
                    ts.startFrame = new ParticleSystem.MinMaxCurve(0f, frames - 0.01f);
                }
                else if (idx != null)
                {
                    ts.frameOverTime = Curve(idx, 0, 1f / frames);
                }
                else ts.frameOverTime = new ParticleSystem.MinMaxCurve(0f);
            }

            // Collision
            var coll = M(e, "Collision");
            if (coll != null)
            {
                var c = ps.collision;
                c.enabled = true;
                c.type = ParticleSystemCollisionType.World;
                c.mode = ParticleSystemCollisionMode.Collision3D;
                bool freeze = V(coll, "CollisionCompletionOption", "") == "EPCC_FreezeMovement";
                c.bounce = freeze ? 0f : Mathf.Clamp01(Mean(D(coll, "DampingFactor"), 2));
                c.dampen = freeze ? 1f : 0f;
                c.lifetimeLoss = 0f;
                c.quality = ParticleSystemCollisionQuality.Medium;
            }

            foreach (var m in e.modules.Where(m => m.enabled))
                if (!Known.Contains(m.type)) skipped.Add(m.type);

            // Renderer
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            r.SetActiveVertexStreams(new List<ParticleSystemVertexStream> {
                ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Normal, ParticleSystemVertexStream.Color,
                ParticleSystemVertexStream.UV, ParticleSystemVertexStream.Center, ParticleSystemVertexStream.StableRandomX });
            if (mesh && unityPathOf.TryGetValue(e.mesh ?? "", out var meshPath))
            {
                r.renderMode = ParticleSystemRenderMode.Mesh;
                r.mesh = AssetDatabase.LoadAllAssetsAtPath(meshPath).OfType<Mesh>().FirstOrDefault();
                r.alignment = ParticleSystemRenderSpace.World;
            }
            else if (align == "PSA_Velocity")
            {
                r.renderMode = ParticleSystemRenderMode.Stretch;
                r.velocityScale = 0f;
                float sx = Mathf.Max(1e-4f, Val(size, 0, 0)), sy = Val(size, 0, 1);
                r.lengthScale = sy > 0 ? sy / sx : 1f;
            }
            else r.renderMode = ParticleSystemRenderMode.Billboard;
            var sort = V(req, "SortMode", "PSORTMODE_None");
            r.sortMode = sort switch
            {
                "PSORTMODE_ViewProjDepth" or "PSORTMODE_DistanceToView" => ParticleSystemSortMode.Distance,
                "PSORTMODE_Age_OldestFirst" => ParticleSystemSortMode.YoungestInFront,
                "PSORTMODE_Age_NewestFirst" => ParticleSystemSortMode.OldestInFront,
                _ => ParticleSystemSortMode.None,
            };
            r.sharedMaterial = BuildMaterial(e, byPath, unityPathOf, shader, matPath, hdr);
        }

        static readonly HashSet<string> Known = new() {
            "Required", "Spawn", "TypeDataMesh", "Lifetime", "Size", "SizeMultiplyLife", "Color", "ColorOverLife", "Velocity",
            "VelocityOverLifetime", "Acceleration", "AccelerationDrag", "Rotation", "RotationRate", "MeshRotation",
            "MeshRotationRate", "Location", "LocationPrimitiveSphere", "LocationPrimitiveCylinder", "LocationEmitter",
            "Orbit", "SubUV", "Collision", "ParameterDynamic", "OrientationAxisLock" };

        static void ApplyLocation(ParticleSystem ps, CascadeEmitter e, float _)
        {
            var shape = ps.shape;
            var main = ps.main;
            var loc = M(e, "Location");
            var sph = M(e, "LocationPrimitiveSphere");
            var cyl = M(e, "LocationPrimitiveCylinder");
            Vector3 offset = Vector3.zero;
            CascadeDist start = D(sph ?? cyl, "StartLocation");
            if (start != null) offset = UnityVec(start, Cm, mean: true);
            if (sph != null)
            {
                float rad = Mean(D(sph, "StartRadius"), 0) * Cm;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Sphere;
                shape.radius = Mathf.Max(1e-4f, rad);
                shape.radiusThickness = B(sph, "SurfaceOnly", false) ? 0f : 1f;
                shape.position = offset;
                if (B(sph, "Velocity", false))
                    main.startSpeed = rad * Mean(D(sph, "VelocityScale"), 0) * (B(sph, "SurfaceOnly", false) ? 1f : 0.5f);
            }
            else if (cyl != null)
            {
                float rad = Mean(D(cyl, "StartRadius"), 0) * Cm, h = Mean(D(cyl, "StartHeight"), 0) * Cm;
                shape.enabled = true;
                bool surface = B(cyl, "SurfaceOnly", false);
                if (B(cyl, "Velocity", false))
                {
                    shape.shapeType = ParticleSystemShapeType.Circle;
                    shape.rotation = new Vector3(90f, 0f, 0f);
                    shape.radius = Mathf.Max(1e-4f, rad);
                    shape.radiusThickness = surface ? 0f : 1f;
                    shape.position = offset;
                    main.startSpeed = rad * Mean(D(cyl, "VelocityScale"), 0);
                }
                else
                {
                    shape.shapeType = ParticleSystemShapeType.ConeVolume;
                    shape.angle = 0f;
                    shape.radius = Mathf.Max(1e-4f, rad);
                    shape.length = Mathf.Max(1e-4f, h);
                    shape.radiusThickness = surface ? 0f : 1f;
                    shape.rotation = new Vector3(-90f, 0f, 0f);
                    shape.position = offset - new Vector3(0f, h * 0.5f, 0f);
                }
            }
            else if (loc != null)
            {
                var d = D(loc, "StartLocation");
                if (d == null) return;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Box;
                var min = UnityVec(d, Cm, mean: false, max: false);
                var max = Random(d) ? UnityVec(d, Cm, mean: false, max: true) : min;
                shape.position = (min + max) * 0.5f;
                shape.scale = new Vector3(Mathf.Abs(max.x - min.x), Mathf.Abs(max.y - min.y), Mathf.Abs(max.z - min.z));
            }
        }

        static Vector3 UnityVec(CascadeDist d, float k, bool mean, bool max = false)
        {
            float Get(int a) => mean ? Mean(d, a) : Val(d, 0, a, max);
            return new Vector3(Get(0) * k, Get(2) * k, -Get(1) * k);
        }

        static ParticleSystem.MinMaxGradient StartColor(CascadeDist c, CascadeDist a, float hdr)
        {
            Color At(bool max) => new(
                c == null ? 1f : Val(c, 0, 0, max) / hdr, c == null ? 1f : Val(c, 0, 1, max) / hdr, c == null ? 1f : Val(c, 0, 2, max) / hdr,
                a == null ? 1f : Mathf.Clamp01(Val(a, 0, 0, max)));
            return Random(c) || Random(a) ? new ParticleSystem.MinMaxGradient(At(false), At(true)) : new ParticleSystem.MinMaxGradient(At(false));
        }

        static Gradient Gradient(CascadeDist c, CascadeDist a, float hdr)
        {
            var g = new Gradient();
            GradientColorKey[] ck = { new(Color.white, 0f), new(Color.white, 1f) };
            GradientAlphaKey[] ak = { new(1f, 0f), new(1f, 1f) };
            if (c != null)
            {
                var idx = Pick(c);
                ck = idx.Select(i => new GradientColorKey(new Color(Val(c, i, 0) / hdr, Val(c, i, 1) / hdr, Val(c, i, 2) / hdr), Mathf.Clamp01(TimeOf(c, i)))).ToArray();
            }
            if (a != null)
            {
                var idx = Pick(a);
                ak = idx.Select(i => new GradientAlphaKey(Mathf.Clamp01(Val(a, i, 0)), Mathf.Clamp01(TimeOf(a, i)))).ToArray();
            }
            g.SetKeys(ck, ak);
            return g;
        }

        /// <summary>At most 8 entries (Unity gradient limit), evenly picked, first and last kept.</summary>
        static int[] Pick(CascadeDist d)
        {
            int n = Mathf.Max(1, d.count);
            if (n <= 8) return Enumerable.Range(0, n).ToArray();
            return Enumerable.Range(0, 8).Select(k => Mathf.RoundToInt(k * (n - 1) / 7f)).Distinct().ToArray();
        }

        // ---------- material ----------

        static Material BuildMaterial(CascadeEmitter e, Dictionary<string, ManifestAsset> byPath, Dictionary<string, string> unityPathOf,
            Shader shader, string path, float hdr)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            bool isNew = mat == null;
            if (isNew) mat = new Material(shader);
            else mat.shader = shader;
            mat.name = Path.GetFileNameWithoutExtension(path);

            byPath.TryGetValue(e.material ?? "", out var um);
            var texList = um?.textures?.Select(t => t.texture).Where(t => !string.IsNullOrEmpty(t)).ToList() ?? new List<string>();
            var baseTex = um?.baseColorTextures?.FirstOrDefault(t => unityPathOf.ContainsKey(t))
                          ?? texList.FirstOrDefault(t => unityPathOf.ContainsKey(t) && !IsMask(t));
            Texture2D tex = baseTex != null ? AssetDatabase.LoadAssetAtPath<Texture2D>(unityPathOf[baseTex]) : null;
            mat.SetTexture("_BaseMap", tex);
            bool hasAlpha = tex != null && AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(tex)) is TextureImporter ti && ti.DoesSourceTextureHaveAlpha();
            mat.SetFloat("_AlphaFromRed", tex != null && !hasAlpha ? 1f : 0f);
            bool lit = um?.baseColorTextures?.Count > 0;
            mat.SetFloat("_Lit", lit ? 1f : 0f);
            mat.SetFloat("_Intensity", hdr);
            mat.SetFloat("_Cull", um != null && um.twoSided ? 0f : 2f);

            var blend = um?.blendMode ?? "BLEND_TRANSLUCENT";
            int mode = blend == "BLEND_ADDITIVE" ? 1 : blend == "BLEND_MASKED" || blend == "BLEND_OPAQUE" ? 2 : 0;
            mat.SetFloat("_BlendMode", mode);
            switch (mode)
            {
                case 1: mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One); mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One); mat.SetFloat("_ZWrite", 0); mat.renderQueue = 3000; break;
                case 2: mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One); mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.Zero); mat.SetFloat("_ZWrite", 1); mat.renderQueue = 2450; break;
                default: mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha); mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha); mat.SetFloat("_ZWrite", 0); mat.renderQueue = 3000; break;
            }

            // Wing flap: the UE material moves its vertices (WPO) with a "UV" gradient mask.
            bool flap = um != null && um.wpo && texList.Any(IsMask) && e.kind == "mesh";
            mat.SetFloat("_Flap", flap ? 55f : 0f);
            if (flap) mat.SetFloat("_FlapSpeed", FlapRate(e));

            if (isNew) AssetDatabase.CreateAsset(mat, path);
            else EditorUtility.SetDirty(mat);
            return mat;
        }

        static bool IsMask(string tex)
        {
            var n = tex.Substring(tex.LastIndexOf('/') + 1).ToLowerInvariant();
            return n.EndsWith("_uv") || n.Contains("mask");
        }

        /// <summary>Wing beats per second from the first animated dynamic parameter (Cascade drives the flap with
        /// it): crossings of its mean over the curve's time span.</summary>
        static float FlapRate(CascadeEmitter e)
        {
            var d = M(e, "ParameterDynamic")?.dists.FirstOrDefault(x => x.count > 2 && x.timeScale > 0);
            if (d == null) return 4f;
            float mean = 0f;
            for (int i = 0; i < d.count; i++) mean += Val(d, i, 0);
            mean /= d.count;
            int crossings = 0;
            for (int i = 1; i < d.count; i++) if ((Val(d, i - 1, 0) - mean) * (Val(d, i, 0) - mean) < 0) crossings++;
            float span = (d.count - 1) / d.timeScale;
            return span > 0 ? Mathf.Clamp(crossings * 0.5f / span, 0.5f, 20f) : 4f;
        }
    }
}
