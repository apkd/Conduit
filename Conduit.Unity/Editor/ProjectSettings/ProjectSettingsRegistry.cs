#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{

    /// <summary>Builds the catalog used by the <c>project_settings</c> tool.</summary>
    public sealed class ProjectSettingsRegistry
    {
        readonly List<ProjectSetting> settings = new(2048);
        List<ProjectSetting>? distinctSettings;
        Dictionary<string, (ProjectSetting Setting, int Count)>? registrations;
        string[]? topLevelGroups;
        string? group;

        internal IReadOnlyList<ProjectSetting> Settings => settings;

        internal IReadOnlyList<ProjectSetting> DistinctSettings
        {
            get
            {
                EnsureIndex();
                return distinctSettings!;
            }
        }

        internal IReadOnlyList<string> TopLevelGroups
        {
            get
            {
                EnsureIndex();
                return topLevelGroups!;
            }
        }

        /// <summary>Adds a scalar, enum, Unity object reference, or JSON-serializable project setting.</summary>
        public void Add<T>(string key, Func<T> read, Action<T>? write = null)
        {
            if (read == null)
                throw new ArgumentNullException(nameof(read));

            Register(
                key,
                () => ProjectSettingValueCodec.Format(read(), typeof(T)),
                write == null
                    ? null
                    : value =>
                    {
                        var parsed = (T)ProjectSettingValueCodec.Parse(value, typeof(T))!;
                        write(parsed);
                        return ProjectSettingValueCodec.Format(parsed, typeof(T));
                    }
            );
        }

        internal void Add(string key, Func<string> read, Action<string>? write = null)
            => Register(key, read, WithoutResult(write));

        internal void AddCollectionAppend(
            string key,
            Func<string> read,
            Action<string> add)
            => Register(key, read, add: WithoutResult(add));

        internal void AddCollectionElement(
            string key,
            Func<string> read,
            Action<string> set,
            Action remove)
            => Register(key, read, WithoutResult(set), remove: remove);

        static Func<string, string?>? WithoutResult(Action<string>? write)
            => write == null
                ? null
                : value =>
                {
                    write(value);
                    return null;
                };

        internal void Register(
            string key,
            Func<string> read,
            Func<string, string?>? set = null,
            Func<string, string?>? add = null,
            Action? remove = null,
            bool clearsOnRemove = false)
        {
            string canonicalKey = ProjectSettingKey.Canonicalize(key);
            if (canonicalKey.Length == 0)
                throw new ArgumentException(
                    "A project setting key must contain at least one letter or digit.",
                    nameof(key)
                );

            if (!Includes(canonicalKey))
                return;

            settings.Add(new(canonicalKey, read, set, add, remove, clearsOnRemove));
            distinctSettings = null;
            registrations = null;
            topLevelGroups = null;
        }

        /// <summary>False for a key outside the only group that this registry collects. Its provider can skip loading it.</summary>
        internal bool Includes(string key)
        {
            if (group == null)
                return true;

            var canonicalKey = ProjectSettingKey.Canonicalize(key);
            var separator = canonicalKey.IndexOf('.');
            return canonicalKey.AsSpan(0, separator < 0 ? canonicalKey.Length : separator).SequenceEqual(group);
        }

        internal int CountRegistrations(string key)
        {
            EnsureIndex();
            return registrations!.TryGetValue(key, out var registration)
                ? registration.Count
                : 0;
        }

        internal bool TryGetDistinct(string key, out ProjectSetting setting)
        {
            EnsureIndex();
            if (registrations!.TryGetValue(key, out var registration))
            {
                setting = registration.Setting;
                return true;
            }

            setting = null!;
            return false;
        }

        void EnsureIndex()
        {
            if (distinctSettings != null)
                return;

            var indexed = new Dictionary<string, (ProjectSetting Setting, int Count)>(settings.Count, StringComparer.Ordinal);
            foreach (var setting in settings)
            {
                if (indexed.TryGetValue(setting.Key, out var registration))
                    indexed[setting.Key] = (registration.Setting, registration.Count + 1);
                else
                    indexed.Add(setting.Key, (setting, 1));
            }

            var distinct = new List<ProjectSetting>(indexed.Count);
            foreach (var registration in indexed.Values)
                distinct.Add(registration.Setting);
            distinct.Sort(static (left, right) => ProjectSettingKey.Comparer.Compare(left.Key, right.Key));
            var groups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var setting in distinct)
            {
                var separator = setting.Key.IndexOf('.');
                groups.Add(separator < 0 ? setting.Key : setting.Key[..separator]);
            }

            distinctSettings = distinct;
            registrations = indexed;
            topLevelGroups = new string[groups.Count];
            groups.CopyTo(topLevelGroups);
            Array.Sort(topLevelGroups, StringComparer.Ordinal);
        }

        /// <param name="group">Collects the settings of one top-level group, which takes a fraction of the time.</param>
        internal static ProjectSettingsRegistry Build(string? group = null)
        {
            var registry = new ProjectSettingsRegistry { group = group };

            // built-in and package providers share one discovery and failure-isolation path.
            foreach (var method in TypeCache.GetMethodsWithAttribute<ConduitProjectSettingsProviderAttribute>())
            {
                string provider = $"{method.DeclaringType?.FullName}.{method.Name}";
                int initialCount = registry.settings.Count;
                try
                {
                    var parameters = method.GetParameters();
                    if (!method.IsStatic
                        || method.ReturnType != typeof(void)
                        || parameters.Length != 1
                        || parameters[0].ParameterType != typeof(ProjectSettingsRegistry))
                    {
                        ConduitDiagnostics.Warn(
                            $"Ignoring invalid project settings provider '{provider}'. " +
                            "Providers must be static void methods with one ProjectSettingsRegistry parameter."
                        );
                        continue;
                    }

                    method.Invoke(null, new object[] { registry });
                }
                catch (Exception exception)
                {
                    // provider registration is atomic; a failure must not leave a partial catalog behind.
                    registry.settings.RemoveRange(initialCount, registry.settings.Count - initialCount);
                    ConduitDiagnostics.Warn(
                        $"Project settings provider '{provider}' failed: " +
                        (exception is TargetInvocationException { InnerException: { } inner }
                            ? inner.Message
                            : exception.Message)
                    );
                }
            }

            return registry;
        }
    }
}
