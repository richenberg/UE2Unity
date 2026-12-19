using UnityEngine;

namespace UE2Unity
{
    /// <summary>
    /// An Unreal curve asset (CurveFloat, CurveVector or CurveLinearColor) rebuilt as Unity AnimationCurves.
    /// Gameplay code samples it the way Unreal's Timelines and "Get Vector Value" nodes do.
    /// </summary>
    [CreateAssetMenu(menuName = "UE2Unity/UE Curve")]
    public sealed class UECurveAsset : ScriptableObject
    {
        [Tooltip("Unreal class this curve came from: CurveFloat (1 curve), CurveVector (X, Y, Z) or CurveLinearColor (R, G, B, A).")]
        public string ueType = "CurveFloat";

        [Tooltip("The curves, in Unreal's order (X/Y/Z or R/G/B/A). Time and value units are the Unreal ones (usually seconds and centimetres).")]
        public AnimationCurve[] curves = { AnimationCurve.Linear(0, 0, 1, 1) };

        /// <summary>First curve at time t (CurveFloat).</summary>
        public float Evaluate(float t) => Curve(0)?.Evaluate(t) ?? 0f;

        /// <summary>X, Y, Z at time t (CurveVector), in Unreal's axes and units.</summary>
        public Vector3 EvaluateVector(float t) => new(Value(0, t), Value(1, t), Value(2, t));

        /// <summary>R, G, B, A at time t (CurveLinearColor).</summary>
        public Color EvaluateColor(float t) => new(Value(0, t), Value(1, t), Value(2, t), curves is { Length: > 3 } ? Value(3, t) : 1f);

        /// <summary>Time range covered by all curves (min first key, max last key).</summary>
        public Vector2 TimeRange()
        {
            float lo = float.MaxValue, hi = float.MinValue;
            if (curves != null)
                foreach (var c in curves)
                {
                    if (c == null || c.length == 0) continue;
                    lo = Mathf.Min(lo, c.keys[0].time);
                    hi = Mathf.Max(hi, c.keys[c.length - 1].time);
                }
            return lo > hi ? Vector2.zero : new Vector2(lo, hi);
        }

        AnimationCurve Curve(int i) => curves != null && i < curves.Length ? curves[i] : null;
        float Value(int i, float t) => Curve(i)?.Evaluate(t) ?? 0f;
    }
}
