#nullable enable

using System;
using System.IO;
using UnityEngine;

namespace Conduit
{
    static class ConduitProjectIdentity
    {
        static readonly string projectPath = NormalizeProjectPath(
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."))
        );
        static readonly string pipeName = GetPipeName(projectPath);

        internal static string GetProjectPath()
            => projectPath;

        internal static string GetPipeName()
            => pipeName;

        internal static string GetPipeName(string projectPath)
            => BridgeEndpointNaming.GetPipeName(NormalizeProjectPath(projectPath));

        /// <summary>Tells project paths apart by case only where the file system does, like the server.</summary>
        internal static bool IsSamePath(string left, string right)
        {
#if UNITY_EDITOR_LINUX
            // WSL mounts Windows drives here
            if (left.Length < 7 || !left.StartsWith("/mnt/", StringComparison.Ordinal) || !char.IsLetter(left[5]) || left[6] != '/')
                return string.Equals(left, right, StringComparison.Ordinal);
#endif
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        internal static string NormalizeProjectPath(string path)
        {
            var normalized = path.Trim().Replace('\\', '/');
            const string localhostPrefix = "//wsl.localhost/";
            const string shortPrefix = "//wsl$/";

            var prefixLength = normalized.StartsWith(localhostPrefix, StringComparison.OrdinalIgnoreCase)
                ? localhostPrefix.Length
                : normalized.StartsWith(shortPrefix, StringComparison.OrdinalIgnoreCase)
                    ? shortPrefix.Length
                    : 0;
            if (prefixLength > 0 && normalized.Length > prefixLength)
            {
                var distroSeparatorIndex = normalized.IndexOf('/', prefixLength);
                if (distroSeparatorIndex >= 0 && distroSeparatorIndex < normalized.Length - 1)
                    normalized = $"/{normalized[(distroSeparatorIndex + 1)..].TrimStart('/')}";
            }

            if (normalized.Length >= 2
                && normalized[1] == ':'
                && char.IsLetter(normalized[0]))
            {
                var remainder = normalized.Length == 2
                    ? string.Empty
                    : normalized[2] == '/'
                        ? normalized[3..]
                        : normalized[2..];
                normalized = remainder.StartsWith("mnt/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(remainder, "mnt", StringComparison.OrdinalIgnoreCase)
                    ? $"/{remainder}"
                    : remainder.Length == 0
                        ? $"/mnt/{char.ToLowerInvariant(normalized[0])}"
                        : $"/mnt/{char.ToLowerInvariant(normalized[0])}/{remainder}";
            }

            while (normalized.Length > 1 && normalized.EndsWith("/", StringComparison.Ordinal))
                normalized = normalized[..^1];

            return normalized;
        }
    }
}
