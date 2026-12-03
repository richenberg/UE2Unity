using System.Linq;
using UnityEditor;

namespace UE2Unity.Editor.Import
{
    /// <summary>Keeps UE2UnityPipelineOverride's temporary swap out of ProjectSettings/QualitySettings.asset.</summary>
    public sealed class PipelineOverrideGuard : AssetModificationProcessor
    {
        static string[] OnWillSaveAssets(string[] paths)
        {
            if (UE2UnityPipelineOverride.IsActive && paths.Any(p => p.EndsWith("QualitySettings.asset")))
            {
                UE2UnityPipelineOverride.Suspend();
                // Re-apply once the save has been written (a delayCall can run before it is).
                double due = EditorApplication.timeSinceStartup + 0.5;
                void Tick()
                {
                    if (EditorApplication.timeSinceStartup < due) return;
                    EditorApplication.update -= Tick;
                    UE2UnityPipelineOverride.Resume();
                }
                EditorApplication.update += Tick;
            }
            return paths;
        }
    }
}
