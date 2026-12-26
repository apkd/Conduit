#nullable enable

using System;
using System.Reflection;
using UnityEditor;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ConduitEditorPrefs
    {
        static readonly Action? sync = typeof(EditorPrefs)
            .GetMethod("Sync", BindingFlags.Static | BindingFlags.NonPublic)
            ?.CreateDelegate(typeof(Action)) as Action;

        /// <summary>Stores a value on disk now. A crash or forced quit skips Unity's normal preferences save.</summary>
        internal static void SetDurable(string key, string value)
        {
            if (sync == null)
                throw new MissingMethodException("UnityEditor.EditorPrefs.Sync");

            EditorPrefs.SetString(key, value);
            sync();
        }
    }
}
