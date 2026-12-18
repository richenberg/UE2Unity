using System.IO;
using UE2Unity.Editor.Model;
using UnityEditor;
using UnityEngine;

namespace UE2Unity.Editor.Import
{
    /// <summary>
    /// UE SplineMeshComponent -> a bent copy of the mesh. UE bends the mesh in component space along a cubic
    /// Hermite curve: the coordinate along the forward axis picks the point on the curve (0 at the mesh's
    /// minimum, 1 at its maximum), the other two axes are laid out across the curve, scaled, offset and rolled.
    /// Done in UE space: Unity mesh space (m) = (x, z, -y) / 100 of UE component space (cm).
    /// </summary>
    public static class SplineMeshBender
    {
        public static int Bend(GameObject go, SplineMeshParams sp, string meshDir, string baseName)
        {
            if (sp == null || !sp.Present) return 0;
            int n = 0;
            var root = go.transform;
            foreach (var mf in go.GetComponentsInChildren<MeshFilter>())
            {
                var src = mf.sharedMesh;
                if (src == null) continue;
                // Mesh space -> prefab root space (the FBX child usually sits at identity, but not always).
                var toRoot = root.worldToLocalMatrix * mf.transform.localToWorldMatrix;
                var fromRoot = toRoot.inverse;
                var verts = src.vertices;
                int ax = sp.axis == "Y" ? 1 : sp.axis == "Z" ? 2 : 0;
                var ue = new Vector3[verts.Length];
                float lo = float.MaxValue, hi = float.MinValue;
                for (int i = 0; i < verts.Length; i++)
                {
                    var r = toRoot.MultiplyPoint3x4(verts[i]);
                    ue[i] = new Vector3(r.x, -r.z, r.y) * 100f;
                    lo = Mathf.Min(lo, ue[i][ax]); hi = Mathf.Max(hi, ue[i][ax]);
                }
                if (sp.boundaryMin != sp.boundaryMax) { lo = sp.boundaryMin; hi = sp.boundaryMax; }
                float len = Mathf.Max(hi - lo, 1e-4f);
                int a1 = (ax + 1) % 3, a2 = (ax + 2) % 3;   // X -> (Y, Z), Y -> (Z, X), Z -> (X, Y), as in UE

                var outV = new Vector3[verts.Length];
                for (int i = 0; i < verts.Length; i++)
                {
                    float t = (ue[i][ax] - lo) / len;
                    var p = Slice(sp, t, out var dirX, out var dirY, out var dirZ, out var scale, out var offset);
                    float u = ue[i][a1] * scale.x + offset.x, v = ue[i][a2] * scale.y + offset.y;
                    var w = p + dirY * u + dirZ * v;
                    var unity = new Vector3(w.x, w.z, -w.y) * 0.01f;
                    outV[i] = fromRoot.MultiplyPoint3x4(unity);
                }
                var mesh = Object.Instantiate(src);
                mesh.name = $"{baseName}_{n}";
                mesh.vertices = outV;
                mesh.RecalculateNormals();
                mesh.RecalculateTangents();
                mesh.RecalculateBounds();
                Directory.CreateDirectory(meshDir);
                var path = $"{meshDir}/{mesh.name}.asset";
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.CreateAsset(mesh, path);
                mf.sharedMesh = mesh;
                var mc = mf.GetComponent<MeshCollider>();
                if (mc != null) mc.sharedMesh = mesh;
                n++;
            }
            return n;
        }

        static Vector3 V3(float[] v) => v is { Length: >= 3 } ? new Vector3(v[0], v[1], v[2]) : Vector3.zero;
        static Vector2 V2(float[] v, Vector2 d) => v is { Length: >= 2 } ? new Vector2(v[0], v[1]) : d;

        /// <summary>Point and frame of the curve at t (UE component space), as UE's CalcSliceTransform.</summary>
        static Vector3 Slice(SplineMeshParams sp, float t, out Vector3 x, out Vector3 y, out Vector3 z, out Vector2 scale, out Vector2 offset)
        {
            Vector3 p0 = V3(sp.startPos), t0 = V3(sp.startTangent), p1 = V3(sp.endPos), t1 = V3(sp.endTangent);
            float t2 = t * t, t3 = t2 * t;
            var pos = (2 * t3 - 3 * t2 + 1) * p0 + (t3 - 2 * t2 + t) * t0 + (-2 * t3 + 3 * t2) * p1 + (t3 - t2) * t1;
            var d = (6 * t2 - 6 * t) * p0 + (3 * t2 - 4 * t + 1) * t0 + (-6 * t2 + 6 * t) * p1 + (3 * t2 - 2 * t) * t1;
            x = d.sqrMagnitude > 1e-8f ? d.normalized : (p1 - p0).normalized;
            var up = V3(sp.up); if (up.sqrMagnitude < 1e-6f) up = Vector3.forward;   // UE default: +Z
            y = Vector3.Cross(up, x).normalized;
            if (y.sqrMagnitude < 1e-6f) y = Vector3.Cross(Vector3.right, x).normalized;
            z = Vector3.Cross(x, y);
            float roll = Mathf.Lerp(sp.startRoll, sp.endRoll, t);
            if (Mathf.Abs(roll) > 1e-5f)
            {
                float c = Mathf.Cos(roll), s = Mathf.Sin(roll);
                var ry = c * y + s * z; z = -s * y + c * z; y = ry;
            }
            scale = Vector2.Lerp(V2(sp.startScale, Vector2.one), V2(sp.endScale, Vector2.one), t);
            offset = Vector2.Lerp(V2(sp.startOffset, Vector2.zero), V2(sp.endOffset, Vector2.zero), t);
            return pos;
        }
    }
}
