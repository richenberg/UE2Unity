using UnityEngine;
using UnityEngine.Events;

namespace UE2Unity
{
    /// <summary>
    /// Receives the AnimationEvents that UE2Unity creates from Unreal Anim Notifies.
    /// Add it next to the Animator; hook onNotify / onSection in the inspector or in code.
    /// </summary>
    [AddComponentMenu("UE2Unity/UE Notify Receiver")]
    public sealed class UENotifyReceiver : MonoBehaviour
    {
        [System.Serializable] public sealed class StringEvent : UnityEvent<string> { }

        public StringEvent onNotify = new();
        public StringEvent onSection = new();
        public bool logToConsole;

        // Called by AnimationEvents generated from UE Anim Notifies.
        public void OnUENotify(string notifyName)
        {
            if (logToConsole) Debug.Log($"[UE2Unity] Notify '{notifyName}' on {name}", this);
            onNotify.Invoke(notifyName);
        }

        // Called by AnimationEvents generated from UE Montage sections.
        public void OnUESection(string sectionName)
        {
            if (logToConsole) Debug.Log($"[UE2Unity] Section '{sectionName}' on {name}", this);
            onSection.Invoke(sectionName);
        }
    }
}
