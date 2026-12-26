#nullable enable

#if ENABLE_CORECLR
using System.Diagnostics.CodeAnalysis;
#endif
#if MODULE_SCREENCAPTURE
using System;
using System.Threading;
using System.Threading.Tasks;
#endif
using UnityEngine;

// No scene references this assembly. The linker must still process its startup method.
[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace Conduit.Runtime
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class RuntimeBridgeBootstrap
    {
        static RuntimeBridgeBehaviour? behaviour;

#if ENABLE_CORECLR
        // The player has no static calls to the API of snippets compiled after the build.
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ConduitReflect))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ConduitRuntimeSearch))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicConstructors, typeof(MethodDetour))]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            if (Application.isEditor || behaviour != null)
                return;

            BridgeLogs.Configure(true);
            var gameObject = new GameObject("Conduit Player Bridge")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            UnityEngine.Object.DontDestroyOnLoad(gameObject);
            behaviour = gameObject.AddComponent<RuntimeBridgeBehaviour>();
        }

        internal static void RequestQuit()
        {
            if (behaviour != null)
                behaviour.RequestQuit();
        }

#if MODULE_SCREENCAPTURE
        internal static Task<Texture2D> CaptureScreenshotAsync(CancellationToken ct) =>
            behaviour != null
                ? behaviour.CaptureScreenshotAsync(ct)
                : Task.FromException<Texture2D>(
                    new InvalidOperationException("The MCP player bridge is not initialized.")
                );
#endif
    }
}
