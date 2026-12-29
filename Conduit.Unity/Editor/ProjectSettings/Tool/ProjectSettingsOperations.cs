#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace Conduit
{
    static class ProjectSettingsOperations
    {
        static readonly string[] compilerSettings =
        {
            "scripting_define_symbols", "additional_compiler_arguments", "api_compatibility_level", "scripting_backend",
            "allow_unsafe_code", "use_deterministic_compilation", "suppress_common_warnings",
        };
        static readonly string[] restartSettings = { "player_settings.active_input_handler", "player_settings.gc_incremental" };

        internal static string Execute(PendingOperationState operation)
        {
            // a read that names its group needs none of the others, which take most of the time to collect
            var group = ParseOperation(operation.Args.Length > 0 ? operation.Args[0] : null) == ProjectSettingsOperation.Get
                ? ProjectSettingKey.Canonicalize(operation.Target ?? string.Empty).Split('.')[0]
                : string.Empty;
            var registry = group.Length > 0 ? ProjectSettingsRegistry.Build(group) : null;
            return Execute(operation, registry is { Settings: { Count: > 0 } } ? registry : ProjectSettingsRegistry.Build());
        }

        internal static string Execute(
            PendingOperationState operation,
            ProjectSettingsRegistry registry)
        {
            var requestedOperation = ParseOperation(operation.Args.Length > 0 ? operation.Args[0] : null);
            var key = operation.Target ?? string.Empty;
            if (requestedOperation != ProjectSettingsOperation.Get
                && EditorApplication.isPlayingOrWillChangePlaymode)
                throw new ToolInputException(
                    "Project settings cannot be changed in Play Mode. Call `editmode` first."
                );

            return requestedOperation switch
            {
                ProjectSettingsOperation.Get => Get(registry, key),
                ProjectSettingsOperation.Set => Set(operation, registry, key),
                ProjectSettingsOperation.AddElement => AddElement(operation, registry, key),
                ProjectSettingsOperation.RemoveElement => RemoveElement(operation, registry, key),
                _ => throw new ArgumentOutOfRangeException(nameof(requestedOperation)),
            };
        }

        static ProjectSettingsOperation ParseOperation(string? operation)
            => operation?.Trim().ToLowerInvariant() switch
            {
                "get"            => ProjectSettingsOperation.Get,
                "set"            => ProjectSettingsOperation.Set,
                "add_element"    => ProjectSettingsOperation.AddElement,
                "remove_element" => ProjectSettingsOperation.RemoveElement,
                _ => throw new ToolInputException(
                    "`operation` must be `get`, `set`, `add_element` or `remove_element`."
                ),
            };

        static string Get(ProjectSettingsRegistry registry, string query)
        {
            string normalized = ProjectSettingKey.Canonicalize(query);
            var groups = registry.TopLevelGroups;
            if (normalized.Length == 0)
                return ProjectSettingsFormatter.ListGroups(groups);

            string? requestedGroup = groups.FirstOrDefault(group => group == normalized);
            if (requestedGroup == null)
            {
                string compactGroup = ProjectSettingKey.Compact(normalized);
                var compactGroups = groups
                    .Where(group => ProjectSettingKey.Compact(group) == compactGroup)
                    .ToList();
                if (compactGroups.Count == 1)
                    requestedGroup = compactGroups[0];
            }

            if (requestedGroup != null)
            {
                string groupPrefix = requestedGroup + ".";
                var groupSettings = new List<ProjectSetting>();
                ProjectSetting? duplicate = null;
                foreach (var setting in registry.DistinctSettings)
                {
                    if (!setting.Key.StartsWith(groupPrefix, StringComparison.Ordinal))
                        continue;

                    groupSettings.Add(setting);
                    if (duplicate == null && registry.CountRegistrations(setting.Key) > 1)
                        duplicate = setting;
                }
                if (duplicate != null)
                    throw DuplicateKey(
                        duplicate.Key,
                        registry.CountRegistrations(duplicate.Key)
                    );

                return ProjectSettingsFormatter.ReadGroup(requestedGroup, groupSettings);
            }

            var matches = ProjectSettingMatcher.Match(registry, normalized);
            if (matches.Count == 0)
                throw new ToolInputException($"No project settings match `{query.Trim()}`.");

            EnsureUniqueWhenExact(registry, matches);
            return ProjectSettingsFormatter.ReadMatches(query, matches);
        }

        static string Set(
            PendingOperationState operation,
            ProjectSettingsRegistry registry,
            string query)
        {
            var matches = ProjectSettingMatcher.Match(registry, query);
            if (matches.Count == 0)
                throw new ToolInputException($"No project settings match `{query.Trim()}`.");
            if (matches.Count != 1)
                throw ProjectSettingsFormatter.AmbiguousWrite(
                    "set",
                    query,
                    matches.Select(setting => setting.Key)
                );

            var setting = GetUnique(registry, matches[0]);
            RequireOperation(setting, ProjectSettingOperations.Set, "set");
            string previous = operation.ProjectSettingPrevious ??= setting.Read();
            if (operation.IsRestored)
            {
                string restoredValue = setting.Read();
                // the setter caused the reload; replay only when the setting still has its original value.
                if (restoredValue != previous)
                    return $"Set {setting.Key}: {previous} -> {restoredValue}";
            }

            operation.Target = setting.Key;
            string? requested = null;
            SaveAndApply(operation, () => requested = setting.SetValue!(operation.Snippet ?? "null"));
            var stored = ReadStored(setting, requested, previous);
            return $"Set {setting.Key}: {previous} -> {stored}{(stored == previous ? string.Empty : ApplyEffect(setting.Key))}";
        }

        static string AddElement(
            PendingOperationState operation,
            ProjectSettingsRegistry registry,
            string query)
        {
            if (operation.IsRestored)
            {
                string resolvedKey = ProjectSettingKey.Canonicalize(query);
                var applied = registry.Settings
                    .Where(setting => setting.Key == resolvedKey
                                      && Supports(setting, ProjectSettingOperations.RemoveElement))
                    .ToList();
                if (applied.Count == 1)
                    return $"Added {resolvedKey}: <absent> -> {applied[0].Read()}";
                if (applied.Count > 1)
                    throw DuplicateKey(resolvedKey, applied.Count);

                query = CollectionKey(resolvedKey);
            }

            var appendSettings = registry.Settings
                .Where(setting => Supports(setting, ProjectSettingOperations.AddElement))
                .ToLookup(setting => CollectionKey(setting.Key), StringComparer.Ordinal);
            var matches = ProjectSettingMatcher.MatchKeys(
                appendSettings.Select(group => group.Key),
                query
            );
            if (matches.Count == 0)
                throw new ToolInputException($"No project setting collections match `{query.Trim()}`.");
            if (matches.Count != 1)
                throw ProjectSettingsFormatter.AmbiguousWrite(
                    "add an element to",
                    query,
                    matches,
                    "project setting collections"
                );

            var candidates = appendSettings[matches[0]].ToList();
            if (candidates.Count != 1)
                throw new ToolInputException(
                    $"Project setting collection `{matches[0]}` has {candidates.Count} append registrations. "
                    + "Each provider must register globally unique collection keys."
                );

            var setting = candidates[0];
            RequireOperation(setting, ProjectSettingOperations.AddElement, "add_element");
            operation.Target = setting.Key;
            string previous = setting.Read();
            string? requested = null;
            SaveAndApply(operation, () => requested = setting.AddValue!(operation.Snippet ?? "null"));
            return $"Added {setting.Key}: <absent> -> {ReadStored(setting, requested, previous)}{ApplyEffect(setting.Key)}";
        }

        static string RemoveElement(
            PendingOperationState operation,
            ProjectSettingsRegistry registry,
            string query)
        {
            if (operation.IsRestored && operation.ProjectSettingPrevious is { } restoredPrevious)
                return DescribeRemoval(ProjectSettingKey.Canonicalize(query), restoredPrevious);

            var removable = registry.Settings
                .Where(setting => Supports(setting, ProjectSettingOperations.RemoveElement))
                .ToList();
            var matches = ProjectSettingMatcher.Match(removable, query);
            if (matches.Count == 0)
                throw new ToolInputException($"No removable project setting elements match `{query.Trim()}`.");
            if (matches.Count != 1)
                throw ProjectSettingsFormatter.AmbiguousWrite(
                    "remove an element matching",
                    query,
                    matches.Select(setting => setting.Key)
                );

            var setting = GetUnique(registry, matches[0]);
            RequireOperation(setting, ProjectSettingOperations.RemoveElement, "remove_element");
            string previous = operation.ProjectSettingPrevious ??= setting.Read();
            operation.Target = setting.Key;
            SaveAndApply(operation, setting.RemoveElement!);
            if (setting.ClearsOnRemove)
                ReadStored(setting, ProjectSettingValueCodec.Format(string.Empty, typeof(string)), previous);
            return DescribeRemoval(setting.Key, previous) + ApplyEffect(setting.Key);

            string DescribeRemoval(string key, string value)
                => registry.TryGetDistinct(key, out var slot) && slot.ClearsOnRemove
                    ? $"Cleared {key}: {value}"
                    : $"Removed {key}: {value} -> <removed>";
        }

        // Unity validates its settings after a write. it can store another value, or keep the previous one.
        static string ReadStored(ProjectSetting setting, string? requested, string previous)
        {
            string stored = setting.Read();
            if (requested == null || stored == requested)
                return stored;
            return stored != previous
                ? $"{stored}\nUnity adjusted the requested value {requested}."
                : throw new ToolInputException($"Unity rejected the change. `{setting.Key}` is still {stored}.");
        }

        static string ApplyEffect(string key)
        {
            if (restartSettings.Contains(key))
                return "\nThe change takes effect after the Editor restarts.";
            if (!key.StartsWith("player_settings.", StringComparison.Ordinal) || !compilerSettings.Any(name => key.Contains(name, StringComparison.Ordinal)))
                return string.Empty;

            // Unity notices a changed file by itself, but only some seconds later
            CompilationPipeline.RequestScriptCompilation();
            return $"\nUnity compiles the scripts again. Call `{BridgeCommandTypes.RefreshAssetDatabase}` to wait for the result.";
        }

        static void EnsureUniqueWhenExact(
            ProjectSettingsRegistry registry,
            IReadOnlyList<ProjectSetting> matches)
        {
            if (matches.Count == 1)
                GetUnique(registry, matches[0]);
        }

        static InvalidOperationException DuplicateKey(string key, int registrations)
            => new(
                $"Project setting key `{key}` was registered {registrations} times. "
                + "Each provider must register globally unique keys."
            );

        static string CollectionKey(string appendKey)
        {
            int separator = appendKey.LastIndexOf('.');
            return separator < 0 ? appendKey : appendKey[..separator];
        }

        static void SaveAndApply(
            PendingOperationState operation,
            Action apply)
        {
            OperationPersistence.SaveActiveOperation(operation, BridgeCommandKind.ProjectSettings);
            apply();
            SelectiveAssetSave.SaveProjectSettings();
        }

        static void RequireOperation(
            ProjectSetting setting,
            ProjectSettingOperations required,
            string operation)
        {
            if (Supports(setting, required))
                return;
            if (setting.Operations == ProjectSettingOperations.None)
                throw new ToolInputException($"Project setting `{setting.Key}` is read-only.");

            throw new ToolInputException(
                $"Project setting `{setting.Key}` does not support {operation}."
            );
        }

        static bool Supports(ProjectSetting setting, ProjectSettingOperations operation)
            => (setting.Operations & operation) != 0;

        static ProjectSetting GetUnique(ProjectSettingsRegistry registry, ProjectSetting setting)
        {
            int registrations = registry.CountRegistrations(setting.Key);
            if (registrations != 1)
                throw DuplicateKey(setting.Key, registrations);
            return setting;
        }

        enum ProjectSettingsOperation
        {
            Get,
            Set,
            AddElement,
            RemoveElement,
        }

    }
}
