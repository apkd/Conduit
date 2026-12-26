#nullable enable

using System;
using UnityEditor;
using Object = UnityEngine.Object;

namespace Conduit
{
    /// <summary>Saves chosen assets while the user's other unsaved edits stay in memory.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class SelectiveAssetSave : AssetModificationProcessor
    {
        static Predicate<string>? isSelected;

        internal static void Save(Object target)
        {
            var targetPath = AssetDatabase.GetAssetPath(target);
            Save(path => path == targetPath);
        }

        internal static void SaveProjectSettings()
            => Save(static path => path.StartsWith("ProjectSettings/", StringComparison.Ordinal));

        // SaveAssetIfDirty never writes ProjectSettings assets and skips version control hooks, so this filters a full save.
        static void Save(Predicate<string> selection)
        {
            isSelected = selection;
            try
            {
                AssetDatabase.SaveAssets();
            }
            finally
            {
                isSelected = null;
            }
        }

        static string[] OnWillSaveAssets(string[] paths)
            => isSelected == null ? paths : Array.FindAll(paths, isSelected);
    }
}
