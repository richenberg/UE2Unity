using UnityEngine;

namespace UE2Unity
{
    /// <summary>
    /// Publishes a top-down colour map of an imported landscape (the stand-in for UE's runtime virtual texture) as
    /// shader globals, so plants can blend their base into the ground colour under them:
    /// _UE2U_TerrainColor (texture) and _UE2U_TerrainRect = (min x, min z, 1 / size x, 1 / size z) in metres.
    /// </summary>
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class UE2UnityTerrainColor : MonoBehaviour
    {
        [Tooltip("Top-down colour of the terrain (made by the importer from the paint layers).")]
        public Texture2D colorMap;
        [Tooltip("World size covered by the map (m, x and z). Starts at this object's position.")]
        public Vector2 size = new(100, 100);

        static readonly int MapId = Shader.PropertyToID("_UE2U_TerrainColor");
        static readonly int RectId = Shader.PropertyToID("_UE2U_TerrainRect");

        void OnEnable() => Publish();
        void OnValidate() => Publish();
        // Also every frame: the importer fills colorMap after AddComponent (OnEnable already ran with no map),
        // and a domain reload or another scene can clear the globals.
        void Update() => Publish();

        void Publish()
        {
            if (colorMap == null || size.x <= 0 || size.y <= 0) return;
            var p = transform.position;
            Shader.SetGlobalTexture(MapId, colorMap);
            Shader.SetGlobalVector(RectId, new Vector4(p.x, p.z, 1f / size.x, 1f / size.y));
        }

        void OnDisable() => Shader.SetGlobalVector(RectId, Vector4.zero);
    }
}
