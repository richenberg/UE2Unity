using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// Replaces UE Chaos Cloth with Unity's Cloth component. UE paint (max distance per vertex) does not
    /// survive FBX, so it is rebuilt: vertices outside cloth sections are pinned, and inside a cloth section
    /// the allowed movement grows from 0 at the section's top edge (where it hangs from the body) downward.
    /// Leg and pelvis bones get capsule colliders so the cloth does not pass through the legs.
    /// </summary>
    public static class ClothSetup
    {
        const float PinnedBand = 0.12f;     // top fraction of the cloth height kept pinned
        const float MaxDistanceM = 0.25f;   // movement allowed at the bottom edge

        static readonly string[][] Capsules =
        {
            new[] { "pelvis", "spine_01" },
            new[] { "thigh_l", "calf_l" }, new[] { "thigh_r", "calf_r" },
            new[] { "calf_l", "foot_l" },  new[] { "calf_r", "foot_r" },
        };

        public const string Marker = "UE2UCloth__";   // export.py: material name on cloth slots

        /// <summary>Runs in the model postprocessor: marker materials name the cloth submeshes. Swaps each
        /// marker for the slot's real material and adds the Cloth. Returns the number of renderers set up.</summary>
        public static int ApplyToModel(GameObject root, System.Func<string, Material> materialForSlot)
        {
            int count = 0;
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mats = smr.sharedMaterials;
                var sub = new HashSet<int>();
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null || !mats[i].name.StartsWith(Marker)) continue;
                    sub.Add(i);
                    var real = materialForSlot(mats[i].name.Substring(Marker.Length));
                    if (real != null) mats[i] = real;
                }
                if (sub.Count == 0) continue;
                smr.sharedMaterials = mats;
                if (Apply(smr, sub)) count++;
            }
            return count;
        }

        static bool Apply(SkinnedMeshRenderer smr, ISet<int> clothSubmeshes)
        {
            if (smr.sharedMesh == null) return false;
            var mesh = smr.sharedMesh;
            var verts = mesh.vertices;

            var isCloth = new bool[verts.Length];
            for (int s = 0; s < mesh.subMeshCount; s++)
                if (clothSubmeshes.Contains(s))
                    foreach (var i in mesh.GetIndices(s)) isCloth[i] = true;

            float top = float.MinValue, bottom = float.MaxValue;
            for (int i = 0; i < verts.Length; i++)
                if (isCloth[i]) { top = Mathf.Max(top, verts[i].y); bottom = Mathf.Min(bottom, verts[i].y); }
            float height = Mathf.Max(top - bottom, 1e-4f);

            // Per mesh vertex; a position shared with a body vertex stays pinned (the seam).
            var perVertex = new float[verts.Length];
            for (int i = 0; i < verts.Length; i++)
            {
                if (!isCloth[i]) continue;
                float t = Mathf.Clamp01(((top - verts[i].y) / height - PinnedBand) / (1 - PinnedBand));
                perVertex[i] = t * t * MaxDistanceM;
            }
            var welded = new Dictionary<Vector3, int>();
            var weldedMax = new List<float>();
            var weldedOf = new int[verts.Length];
            for (int i = 0; i < verts.Length; i++)
            {
                if (!welded.TryGetValue(verts[i], out var w)) { w = weldedMax.Count; welded[verts[i]] = w; weldedMax.Add(perVertex[i]); }
                else weldedMax[w] = Mathf.Min(weldedMax[w], isCloth[i] ? perVertex[i] : 0);
                weldedOf[i] = w;
            }

            var cloth = smr.GetComponent<Cloth>();
            if (cloth == null) cloth = smr.gameObject.AddComponent<Cloth>();
            int n = cloth.vertices.Length;
            float[] src = n == weldedMax.Count || n == 0 ? weldedMax.ToArray()
                        : n == verts.Length ? perVertex
                        : null;
            if (src == null) { Object.DestroyImmediate(cloth); return false; }

            cloth.coefficients = src.Select(d => new ClothSkinningCoefficient
            {
                maxDistance = d,
                collisionSphereDistance = float.MaxValue,
            }).ToArray();
            cloth.stretchingStiffness = 0.9f;
            cloth.bendingStiffness = 0.3f;
            cloth.damping = 0.1f;
            cloth.useGravity = true;
            cloth.worldVelocityScale = 0.5f;
            cloth.worldAccelerationScale = 0.8f;
            cloth.capsuleColliders = BuildColliders(smr);
            return true;
        }

        static CapsuleCollider[] BuildColliders(SkinnedMeshRenderer smr)
        {
            var bones = smr.bones.Where(b => b != null).GroupBy(b => b.name).ToDictionary(g => g.Key, g => g.First());
            var list = new List<CapsuleCollider>();
            foreach (var pair in Capsules)
            {
                if (!bones.TryGetValue(pair[0], out var a) || !bones.TryGetValue(pair[1], out var b)) continue;
                var t = a.Find("UE2Unity_ClothCollider");
                var holder = t != null ? t.gameObject : new GameObject("UE2Unity_ClothCollider");
                holder.transform.SetParent(a, false);
                var c = holder.GetComponent<CapsuleCollider>();
                if (c == null) c = holder.AddComponent<CapsuleCollider>();
                var end = a.InverseTransformPoint(b.position);
                float len = end.magnitude;
                var axis = end.normalized;
                c.direction = Mathf.Abs(axis.x) > Mathf.Abs(axis.y) ? (Mathf.Abs(axis.x) > Mathf.Abs(axis.z) ? 0 : 2)
                                                                     : (Mathf.Abs(axis.y) > Mathf.Abs(axis.z) ? 1 : 2);
                c.center = end * 0.5f;
                c.radius = pair[0] == "pelvis" ? len * 0.9f : len * 0.18f;
                c.height = len + c.radius * 2;
                c.isTrigger = true; // only for cloth; keeps physics queries clean
                list.Add(c);
            }
            return list.ToArray();
        }
    }
}
