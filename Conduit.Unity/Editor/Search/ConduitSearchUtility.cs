#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.Search;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static partial class ConduitSearchUtility
    {
        internal const int MaxResults = 25;
        const string UnsavedScene = "unsaved scene";
        static readonly string[] SearchProviderIds = { "asset", "scene" };
        // Unity's public API tells that a query is invalid, but not why
        static readonly Func<SearchContext, IEnumerable<SearchQueryError>>? getSearchErrors
            = (Func<SearchContext, IEnumerable<SearchQueryError>>?)typeof(SearchContext)
                .GetMethod("GetAllErrors", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.CreateDelegate(typeof(Func<SearchContext, IEnumerable<SearchQueryError>>));

        internal static List<ResolvedObjectMatch> Resolve(string query, int maxResults = MaxResults + 1)
            => Resolve(query, maxResults, includeAllSearchResults: false, out _);

        internal static List<ResolvedObjectMatch> ResolveAll(string query)
            => Resolve(query, int.MaxValue, includeAllSearchResults: true, out _);

        /// <summary>Finds the one object that a query names, or explains why it does not name exactly one.</summary>
        internal static ResolvedObjectMatch ResolveTarget(string query)
            => Resolve(query, MaxResults + 1, includeAllSearchResults: false, out var problems) switch
            {
                { Count: 1 } matches => matches[0],
                { Count: 0 }         => throw new ToolInputException(FormatNoMatches(query) + problems),
                var matches          => throw new ToolInputException(FormatMatches(matches, includeHint: true)),
            };

        static List<ResolvedObjectMatch> Resolve(string query, int maxResults, bool includeAllSearchResults, out string problems)
        {
            problems = string.Empty;
            var normalizedQuery = query?.Trim() ?? string.Empty;
            if (normalizedQuery.Length == 0)
                return new();

            if (TryResolveDirect(normalizedQuery, maxResults, out var directMatches))
                return directMatches;

            return SearchByQuery(normalizedQuery, maxResults, includeAllSearchResults, out problems);
        }

        internal static bool TryResolveDirect(string query, int maxResults, out List<ResolvedObjectMatch> matches)
        {
            var normalizedQuery = query?.Trim() ?? string.Empty;
            matches = null!;
            if (normalizedQuery.Length == 0)
                return false;

            // direct selectors bypass Unity Search query parsing, so exact paths and IDs keep stable meaning.
            // ConduitSearch uses this path before adding generic type filters.
            if (IsEditorWindowQuery(normalizedQuery))
            {
                matches = ResolveEditorWindowQuery(normalizedQuery, maxResults);
                return true;
            }

            if (TryResolveObjectId(normalizedQuery, out var objectIdMatch, out var isObjectIdQuery))
            {
                matches = new() { objectIdMatch };
                return true;
            }

            if (isObjectIdQuery)
            {
                matches = new();
                return true;
            }

            if (TryResolveAssetPath(normalizedQuery, out var assetMatch))
            {
                matches = new() { assetMatch };
                return true;
            }

            if (LooksLikeHierarchyPath(normalizedQuery))
            {
                var hierarchyMatches = ResolveHierarchyPath(normalizedQuery, maxResults);
                if (hierarchyMatches.Count > 0)
                {
                    matches = hierarchyMatches;
                    return true;
                }
            }

            return false;
        }

        internal static string Search(string query)
        {
            var normalizedQuery = query?.Trim() ?? string.Empty;
            if (UnityTestSearch.TryParse(normalizedQuery, out var testSearch))
                return UnityTestSearch.Search(normalizedQuery, testSearch);

            var matches = Resolve(normalizedQuery, MaxResults + 1, includeAllSearchResults: false, out var problems);
            return matches.Count == 0
                ? FormatNoMatches(normalizedQuery) + problems
                : FormatMatches(matches, includeHint: false);
        }

        internal static string[] ResolveAssetPaths(string query)
        {
            var normalizedQuery = query?.Trim() ?? string.Empty;
            if (normalizedQuery.Length == 0)
                return Array.Empty<string>();

            var assetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var match in ResolveAll(normalizedQuery))
                CollectImportableAssetPaths(match, assetPaths);

            return ConduitPatternUtility.SortStrings(assetPaths, StringComparer.OrdinalIgnoreCase);
        }

        internal static string FormatNoMatches(string query)
        {
            var normalizedQuery = query?.Trim() ?? string.Empty;
            return ShouldWarnAboutUnsupportedOrSyntax(normalizedQuery)
                ? "Unity Search does not support `or`. Run separate queries instead."
                : $"No matches for `{normalizedQuery}`.";
        }

        static bool ShouldWarnAboutUnsupportedOrSyntax(string query)
            => !string.IsNullOrWhiteSpace(query)
               && !IsEditorWindowQuery(query)
               && !query.StartsWith("/", StringComparison.Ordinal)
               && !query.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
               && !query.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
               && !TryGetObjectIdValue(query, out _)
               && !UnityTestSearch.TryParse(query, out _)
               && (query.Contains("||", StringComparison.Ordinal)
                   || query.Contains(" OR ", StringComparison.Ordinal));

        internal static string FormatMatches(IReadOnlyList<ResolvedObjectMatch> matches, bool includeHint)
        {
            if (matches.Count > 0 && AreEditorWindowMatches(matches))
                return FormatEditorWindowMatches(matches, includeHint);

            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            for (var index = 0; index < Math.Min(matches.Count, MaxResults); index++)
            {
                var match = matches[index];
                builder.Append("- ")
                    .Append(match.Name)
                    .Append(" | ")
                    .Append(match.Location)
                    .Append(" | ")
                    .AppendLine(ConduitObjectId.FormatObjectId(match.ObjectId));
            }

            AppendTruncationNotice(builder, matches.Count);

#if UNITY_6000_2_OR_NEWER
            const string objectIdExample = "eid:<number>";
#else
            const string objectIdExample = "id:<number>";
#endif

            if (includeHint && matches.Count > 1)
            {
                builder.AppendLine();
                builder.AppendLine("Multiple objects match your query.");
                builder.Append($"Rerun with `{objectIdExample}` to select a specific match.");
            }

            return builder.ToTrimmedString();
        }

        internal static string FormatObjects(IReadOnlyList<Object> targets, bool includeHint)
        {
            using var pooledMatches = ConduitPool.GetPooledList<ResolvedObjectMatch>(out var matches);
            // expanded component matches need the same candidate format as resolver matches.
            foreach (var target in targets)
                if (target != null)
                    matches.Add(CreateMatch(target, ResolvedObjectMatchSource.SearchQuery));

            return FormatMatches(matches, includeHint);
        }

        static bool TryResolveObjectId(string query, out ResolvedObjectMatch match, out bool isObjectIdQuery)
        {
            match = default;
            isObjectIdQuery = TryGetObjectIdValue(query, out var candidate);
            if (!isObjectIdQuery
                || candidate.IsEmpty
                || !BridgeObjectId.TryParse(candidate, out var objectId))
                return false;

            var target = ConduitObjectId.ResolveObjectId(objectId);
            if (target == null)
                return false;

#if UNITY_6000_2_OR_NEWER
            match = CreateMatch(target, ResolvedObjectMatchSource.EntityId);
#else
            match = CreateMatch(target, ResolvedObjectMatchSource.InstanceId);
#endif
            return true;
        }

        static bool TryResolveAssetPath(string query, out ResolvedObjectMatch match)
        {
            match = default;
            if (!ConduitAssetPathUtility.TryResolveAssetPath(query, out var assetPath))
                return false;

            var target = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (target == null)
                return false;

            match = CreateMatch(target, ResolvedObjectMatchSource.AssetPath);
            return true;
        }

        static List<ResolvedObjectMatch> ResolveEditorWindowQuery(string query, int maxResults)
        {
            var windowQuery = query["window:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(windowQuery))
                return new();

            var openMatches = FindOpenEditorWindowMatches(windowQuery, maxResults);
            return openMatches.Count > 0 ? openMatches : FindEditorWindowTypeMatches(windowQuery, maxResults);
        }

        static List<ResolvedObjectMatch> ResolveHierarchyPath(string query, int maxResults)
        {
            var normalizedPath = NormalizeHierarchyPath(query);
            var matches = new List<ResolvedObjectMatch>(Math.Min(maxResults, 4));
            using var pooledRoots = ConduitPool.GetPooledList<GameObject>(out var roots);
            using var pooledPending = ConduitPool.GetPooledList<(Transform Transform, int PathOffset)>(out var pending);
            foreach (var scene in GetOpenScenes())
            {
                // match locations are printed as <scene path>:<hierarchy path>, so the same text selects the object again.
                var scenePrefix = ConduitHierarchyPathUtility.FormatScenePath(scene, UnsavedScene) + ":";
                var pathStart = normalizedPath.StartsWith(scenePrefix, StringComparison.Ordinal)
                    ? scenePrefix.Length
                    : 0;

                roots.Clear();
                scene.GetRootGameObjects(roots);
                foreach (var root in roots)
                {
                    pending.Clear();
                    pending.Add((root.transform, pathStart));
                    while (pending.Count > 0)
                    {
                        var lastIndex = pending.Count - 1;
                        var (transform, pathOffset) = pending[lastIndex];
                        pending.RemoveAt(lastIndex);

                        // compare raw name prefixes because Unity object names may contain path separators.
                        var name = transform.name;
                        if (normalizedPath.Length - pathOffset < name.Length
                            || string.CompareOrdinal(normalizedPath, pathOffset, name, 0, name.Length) != 0)
                            continue;

                        var nextOffset = pathOffset + name.Length;
                        if (nextOffset == normalizedPath.Length)
                        {
                            matches.Add(CreateMatch(transform.gameObject, ResolvedObjectMatchSource.HierarchyPath));
                            if (matches.Count >= maxResults)
                                return Deduplicate(matches, maxResults);
                            continue;
                        }

                        if (normalizedPath[nextOffset] != '/')
                            continue;

                        ++nextOffset;
                        for (var childIndex = transform.childCount - 1; childIndex >= 0; --childIndex)
                            pending.Add((transform.GetChild(childIndex), nextOffset));
                    }

                    if (matches.Count >= maxResults)
                        return Deduplicate(matches, maxResults);
                }
            }

            return Deduplicate(matches, maxResults);
        }

        static IEnumerable<Scene> GetOpenScenes()
        {
            if (PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
                yield return stage.scene;

            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (SceneManager.GetSceneAt(index) is { isLoaded: true } scene)
                    yield return scene;
        }

        static List<ResolvedObjectMatch> SearchByQuery(string query, int maxResults, bool includeAllSearchResults, out string problems)
        {
            // Unity Search applies provider limits by default; array-returning APIs need the complete set.
            var searchQuery = includeAllSearchResults ? AddNoResultsLimit(query) : query;
            using var context = SearchService.CreateContext(
                SearchProviderIds,
                searchQuery,
                SearchFlags.Synchronous
            );

            using var items = SearchService.Request(context, SearchFlags.Synchronous);

            var matches = new List<ResolvedObjectMatch>(
                maxResults == int.MaxValue ? MaxResults : Math.Min(maxResults, MaxResults + 1)
            );
            using var pooledObjectIds = ConduitPool.GetPooledSet<ulong>(out var objectIds);
            using var pooledPaths = ConduitPool.GetPooledSet<string>(out var assetPaths);

            foreach (var item in items)
            {
                Add(item.ToObject());
                if (matches.Count >= maxResults)
                    break;
            }

            foreach (var (path, type) in matches.Count < maxResults ? FindAssetsByName(query) : Array.Empty<(string, string?)>())
            {
                if (matches.Count >= maxResults)
                    break;
                if (!assetPaths.Contains(path))
                    Add(LoadAsset(path, type));
            }

            problems = matches.Count == 0 ? DescribeProblems(context, query) : string.Empty;
            SortMatches(matches);
            return matches;

            void Add(Object? target)
            {
                if (target == null)
                    return;

                var match = CreateMatch(target, ResolvedObjectMatchSource.SearchQuery);
                if (!objectIds.Add(match.ObjectId))
                    return;

                matches.Add(match);
                if (match.AssetPath is { Length: > 0 } path)
                    assetPaths.Add(path);
            }
        }

        // Unity Search learns about an asset up to a minute after its import, and skips some folders.
        // the asset database always knows it, but only supports a few filters
        static IEnumerable<(string Path, string? Type)> FindAssetsByName(string query)
        {
            var text = query.StartsWith("p:", StringComparison.OrdinalIgnoreCase) ? query[2..] : query;
            var terms = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var type = terms.FirstOrDefault(static term => term.StartsWith("t:", StringComparison.OrdinalIgnoreCase))?[2..];
            // several types or labels are alternatives here, but Unity Search requires all of them
            return terms.Length > 0 && terms.All(IsSupported) && HasAtMostOne("t:") && HasAtMostOne("l:")
                ? AssetDatabase.FindAssets(string.Join(" ", terms), new[] { "Assets" })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(path => !AssetDatabase.IsValidFolder(path)) // Unity Search does not list folders either
                    .Select(path => (path, type))
                : Array.Empty<(string, string?)>();

            bool HasAtMostOne(string filter)
                => terms.Count(term => term.StartsWith(filter, StringComparison.OrdinalIgnoreCase)) <= 1;

            static bool IsSupported(string term)
            {
                if (term.ToLowerInvariant() is "or" or "and" or "not" || term[0] == '-') // excludes a term
                    return false;

                var value = term.StartsWith("t:", StringComparison.OrdinalIgnoreCase) || term.StartsWith("l:", StringComparison.OrdinalIgnoreCase)
                    ? term[2..]
                    : term;
                return value.Length > 0 && value.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.');
            }
        }

        // a file can match because of an object inside it, like the sprite of a texture
        static Object? LoadAsset(string path, string? typeName)
        {
            var main = AssetDatabase.LoadMainAssetAtPath(path);
            return typeName == null || main is SceneAsset || IsType(main)
                ? main
                : Array.Find(AssetDatabase.LoadAllAssetsAtPath(path), asset => asset is not Component && IsType(asset)) ?? main;

            bool IsType(Object? asset)
            {
                for (var type = asset == null ? null : asset.GetType(); type != null; type = type.BaseType)
                    if (type.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
        }

        /// <summary>A query can be valid for assets, but not for scene objects, or the other way around.</summary>
        static string DescribeProblems(SearchContext context, string query)
        {
            if (getSearchErrors?.Invoke(context).Where(error => error.type == SearchQueryErrorType.Error).ToArray() is not { Length: > 0 } errors)
                return string.Empty;

            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            foreach (var error in errors)
            {
                builder.Append('\n').Append(error.provider?.id).Append(" search: ").Append(error.reason);
                if (error.index >= 0 && error.index < query.Length)
                    builder.Append(" At `").Append(query, error.index, query.Length - error.index).Append("`.");
            }

            return context.providers.All(provider => errors.Any(error => error.provider == provider))
                ? throw new ToolInputException($"Invalid search query `{query}`.{builder}")
                : builder.ToString();
        }

        static string AddNoResultsLimit(string query)
        {
            if (query.IndexOf("+noResultsLimit", StringComparison.OrdinalIgnoreCase) >= 0)
                return query;

            // keep user-authored query text intact and append the provider directive as a separate token.
            return string.IsNullOrWhiteSpace(query)
                ? "+noResultsLimit"
                : query + " +noResultsLimit";
        }

    }
}
