#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Conduit
{
    /// <summary>Unity looks for changed packages only when its window gets focus. An asset refresh does not include them.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class PackageResolution
    {
        const string ResolvedKey = "Conduit.ResolvedPackages";

        // the public method always contacts the registries, which takes seconds
        static readonly Action<bool>? resolveChanges = (Action<bool>?)typeof(Client)
            .GetMethod("Resolve", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null)
            ?.CreateDelegate(typeof(Action<bool>));

        internal static bool IsNeeded => SessionState.GetString(ResolvedKey, string.Empty) != DescribeInputs();

        internal static void Initialize()
        {
            if (SessionState.GetString(ResolvedKey, string.Empty).Length == 0)
                MarkResolved(); // Unity resolves packages before it loads scripts
            Events.registeredPackages += static _ => MarkResolved();
        }

        /// <summary>Starts a resolution. The returned request completes after it, and carries its error.</summary>
        internal static ListRequest Start()
        {
            if (resolveChanges != null)
                resolveChanges(false);
            else
                Client.Resolve();
            return Client.List(offlineMode: true); // Unity handles package requests one after another
        }

        internal static void MarkResolved() => SessionState.SetString(ResolvedKey, DescribeInputs());

        static string DescribeInputs()
            => string.Join("\n",
                PackageInfo.GetAllRegisteredPackages()
                    .Where(package => package.source == PackageSource.Local)
                    .Select(package => package.resolvedPath)
                    .Concat(Directory.GetDirectories("Packages"))
                    .Select(directory => $"{directory}/package.json")
                    .Append("Packages/manifest.json")
                    .Append("Packages/packages-lock.json")
                    .Where(File.Exists)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .Select(path => $"{path} {File.GetLastWriteTimeUtc(path).Ticks}"));
    }
}
