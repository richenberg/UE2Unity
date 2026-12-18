using UnityEngine;

namespace UE2Unity
{
    /// <summary>
    /// UE's ExponentialHeightFog in Unity units (metres, y up, linear colours already scaled for Unity's exposure).
    /// Same maths as UE: density(y) = density * 2^(-falloff * (y - height)), transmittance = 2^(-integral along the ray).
    /// </summary>
    public struct UE2UnityHeightFogData
    {
        /// <summary>Per metre at <see cref="height1"/> (UE FogDensity / 10).</summary>
        public float density1, height1, falloff1;
        public float density2, height2, falloff2;
        /// <summary>Inscattering colour (linear, Unity scene units).</summary>
        public Color color;
        /// <summary>Metres from the camera with no fog.</summary>
        public float startDistance;
        public float maxOpacity;
        /// <summary>Metres past which nothing is fogged; 0 = no cutoff.</summary>
        public float cutoffDistance;
        /// <summary>Glow towards the sun (linear, Unity scene units); black = off.</summary>
        public Color directionalColor;
        public float directionalExponent, directionalStart;
    }

    /// <summary>
    /// A project's own height fog (a URP VolumeComponent) can implement this; the UE2Unity scene importer then adds it
    /// to the level's post-process volume and fills it from UE's fog, instead of using Unity's built-in fog.
    /// </summary>
    public interface IUE2UnityHeightFog
    {
        void ApplyFromUnreal(UE2UnityHeightFogData fog);
    }
}
