#nullable enable

using System;
using System.IO;

namespace Conduit
{
    /// <summary>Tells the server that Unity is reloading its scripts, because the bridge is down meanwhile.</summary>
    static class BridgeReloadMarker
    {
        internal static void Write(string projectPath)
        {
            var path = GetPath(projectPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Empty);
        }

        internal static void Clear(string projectPath)
        {
            var path = GetPath(projectPath);
            if (File.Exists(path))
                File.Delete(path);
        }

        /// <returns>When the reload began, or null if no reload is recorded. A crashed Editor leaves its marker behind.</returns>
        internal static DateTimeOffset? ReadStart(string projectPath)
        {
            var file = new FileInfo(GetPath(projectPath));
            return file.Exists ? file.LastWriteTimeUtc : (DateTimeOffset?)null;
        }

        static string GetPath(string projectPath) => Path.Combine(projectPath, "Library", "Conduit", "reloading");
    }
}
