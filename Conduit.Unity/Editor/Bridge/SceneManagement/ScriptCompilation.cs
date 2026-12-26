#nullable enable

using System;
using System.Reflection;
using UnityEditor;

namespace Conduit
{
    /// <summary>Reads compilation state that Unity does not make public.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ScriptCompilation
    {
        static readonly Func<bool>? isPending = Bind(
            typeof(EditorApplication).Assembly.GetType("UnityEditor.Scripting.ScriptCompilation.EditorCompilationInterface"), "IsCompilationPending");
        static readonly Func<bool>? canReload = Bind(typeof(EditorApplication), "CanReloadAssemblies");

        /// <summary>Unity reports a requested compilation as running only when it starts, some updates later.</summary>
        internal static bool IsRequestedOrRunning => EditorApplication.isCompiling || isPending?.Invoke() == true;

        /// <summary>Unity does not compile while something holds <see cref="EditorApplication.LockReloadAssemblies"/>.</summary>
        internal static bool IsLocked => canReload?.Invoke() == false;

        static Func<bool>? Bind(Type? type, string method)
            => (Func<bool>?)type?
                .GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
                ?.CreateDelegate(typeof(Func<bool>));
    }
}
