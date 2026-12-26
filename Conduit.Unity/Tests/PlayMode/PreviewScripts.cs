#nullable enable

using UnityEngine;

/// <summary>Counts how often Unity activates it. Lives here because scripts of Editor assemblies cannot be attached.</summary>
#if UNITY_7000_0_OR_NEWER
[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
[ExecuteAlways]
public sealed class PreviewScript : MonoBehaviour
{
    public static int Calls;

    void Awake() => Calls++;
    void OnEnable() => Calls++;
}

[ExecuteAlways]
[RequireComponent(typeof(PreviewScript))]
public sealed class DependentPreviewScript : MonoBehaviour
{
    void OnEnable() => PreviewScript.Calls++;
}
