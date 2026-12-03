using UnityEngine;
using UnityEngine.Rendering;

namespace UE2Unity
{
    /// <summary>
    /// Uses a separate render pipeline asset while this scene is loaded (converted UE levels get higher
    /// shadow / AO quality) and restores the project's own asset when the scene goes away, so the host
    /// game's settings are never changed. The editor side keeps the swap out of QualitySettings.asset.
    /// </summary>
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class UE2UnityPipelineOverride : MonoBehaviour
    {
        public RenderPipelineAsset pipeline;

        static UE2UnityPipelineOverride _active;
        static RenderPipelineAsset _original;

        public static bool IsActive => _active != null;
        public static RenderPipelineAsset Original => _original;

        void OnEnable()
        {
            if (pipeline == null || _active != null) return;
            _original = QualitySettings.renderPipeline;
            _active = this;
            QualitySettings.renderPipeline = pipeline;
        }

        // Also covers the asset being assigned after the component was added (importer, inspector).
        void Update() { if (_active == null && pipeline != null) OnEnable(); }
        void OnValidate() { if (isActiveAndEnabled && _active == this && QualitySettings.renderPipeline != pipeline) QualitySettings.renderPipeline = pipeline; }

        void OnDisable()
        {
            if (_active != this) return;
            QualitySettings.renderPipeline = _original;
            _active = null;
            _original = null;
        }

        /// <summary>Editor: put the project asset back around a save, then re-apply.</summary>
        public static void Suspend() { if (_active != null) QualitySettings.renderPipeline = _original; }
        public static void Resume() { if (_active != null) QualitySettings.renderPipeline = _active.pipeline; }
    }
}
