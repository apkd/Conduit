#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Conduit
{
    static partial class ConduitAssetPathUtility
    {
        static IEnumerable<string> EnumerateDirectoryAssets(string directoryAssetPath, string[] normalizedExtensions)
        {
            var projectRootPath = GetProjectRootPath();
            var directoryPath = AssetPathToAbsolutePath(directoryAssetPath, projectRootPath);
            if (!Directory.Exists(directoryPath))
                throw new ToolInputException($"Directory '{directoryAssetPath}' does not exist in the Unity project.");

            return ScanDirectory(directoryPath, CreatePathMappings(directoryAssetPath), normalizedExtensions);
        }

        static IEnumerable<string> EnumerateWildcardAssets(string assetPattern, string[] normalizedExtensions)
        {
            var projectRootPath = GetProjectRootPath();
            var pathMappings = CreatePathMappings(assetPattern);
            var assetRegex = new Regex(
                BuildWildcardRegex(assetPattern),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1) // many wildcards in one pattern can take forever to reject a path
            );

            // only Assets and Packages can map back to Unity asset paths; Library dominates broad project scans.
            var searchRoots = GetSearchRootAssetPath(assetPattern) is { Length: > 0 } searchRootAssetPath
                ? new[] { AssetPathToAbsolutePath(searchRootAssetPath, projectRootPath) }
                : new[] { assetsRootPath, packagesRootPath };
            return searchRoots
                .Where(Directory.Exists)
                .SelectMany(root => ScanDirectory(root, pathMappings, normalizedExtensions))
                .Where(path => assetRegex.IsMatch(path));
        }

        static IEnumerable<string> ScanDirectory(string directoryPath, PathMappings pathMappings, string[] normalizedExtensions)
            => Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories)
                .Where(path => normalizedExtensions.Length > 0
                    ? ConduitPatternUtility.ContainsExtension(normalizedExtensions, GetExtension(path.AsSpan()))
                    : !path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                .Select(path => ConvertNormalizedAbsoluteToAssetPath(path, pathMappings))
                .OfType<string>();

        static string GetSearchRootAssetPath(string assetPattern)
        {
            var wildcardIndex = ConduitPatternUtility.FindWildcardIndex(assetPattern.AsSpan());
            if (wildcardIndex < 0)
                return string.Empty;

            var prefix = assetPattern.AsSpan(0, wildcardIndex);
            var separatorIndex = prefix.LastIndexOf('/');
            return separatorIndex < 0 ? string.Empty : prefix[..separatorIndex].TrimEnd('/').ToString();
        }

    }
}
