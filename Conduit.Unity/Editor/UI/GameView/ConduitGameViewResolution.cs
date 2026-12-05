#nullable enable

using System;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Preset = Conduit.GameViewPresets.Preset;

namespace Conduit
{
    [InitializeOnLoad]
    sealed class ConduitGameViewResolution
    {
        internal static readonly ConduitGameViewResolution Project =
            new("Conduit.GameViewResolution.Backups." + Hash128.Compute(Application.dataPath));
        readonly string backupsKey;
        readonly string activeKey;

        [Serializable]
        sealed class Backup
        {
            public GameViewSizeGroupType group;
            public int index;
            public Preset original;
            public Preset marker;
        }

        [Serializable]
        sealed class Catalog
        {
            public Backup[] entries = Array.Empty<Backup>();
            ILookup<GameViewSizeGroupType, Backup>? groups;
            internal ILookup<GameViewSizeGroupType, Backup> Groups => groups ??= entries.ToLookup(b => b.group);
        }

        // Saved layouts can reintroduce a marker long after a successful restore.
        Catalog? catalog;
        Catalog Backups => catalog ??= EditorPrefs.HasKey(backupsKey)
            ? JsonUtility.FromJson<Catalog>(EditorPrefs.GetString(backupsKey))
            : new Catalog();

        double nextCheck;
        bool recoveryWarningShown;

        static ConduitGameViewResolution()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredEditMode)
                    Project.Restore();
            };
            EditorApplication.quitting += Project.Restore;
            if (EditorPrefs.HasKey(Project.backupsKey))
                EditorApplication.update += Project.CheckForStaleSelections;
        }

        internal ConduitGameViewResolution(string backupsKey)
        {
            this.backupsKey = backupsKey;
            activeKey = backupsKey + ".Active";
        }

        internal bool IsPrepared => SessionState.GetBool(activeKey, false);

        internal void Prepare()
        {
            var settings = ConduitSettings.instance;
            if (settings.LowResolutionPlayMode)
                Prepare(settings.PlayModeResolution);
        }

        internal void Prepare(Vector2Int resolution)
        {
            if (IsPrepared)
                return;

            try
            {
                var view = ConduitGameView.FindOrOpen();
                RecoverSelections();
                var group = GameViewPresets.CurrentGroup;
                var presets = new GameViewPresets(group);
                int index = GameViewPresets.SelectedIndex(view);
                var original = presets.Read(index);
                if (original.HasFixedSize(resolution)
                    || Array.Exists(Backups.entries, b => b.marker.Matches(original)))
                    return;

                var existing = Array.Find(Backups.entries, b =>
                    b.group == group && b.marker.size == resolution && b.original.Matches(original)
                    && presets.Find(original, b.index) == index);
                var backup = existing ?? new Backup
                {
                    group = group,
                    index = index,
                    original = original,
                    marker = new Preset
                    {
                        isFixed = true,
                        size = resolution,
                        name = $"Conduit {resolution.x}x{resolution.y} #{Guid.NewGuid().ToString("N").Substring(0, 16)}",
                    },
                };

                if (existing == null)
                    SaveBackup(backup);
                int target = presets.GetOrAddFixed(backup.marker);
                SessionState.SetBool(activeKey, true);
                GameViewPresets.Select(view, target);
            }
            catch (Exception exception)
            {
                Restore();
                ConduitDiagnostics.Warn($"Could not lower the Game View resolution: {exception.Message}");
            }
        }

        void SaveBackup(Backup backup)
        {
            var updated = new Catalog { entries = Backups.entries.Append(backup).ToArray() };

            // Flush before selecting the marker: a forced quit can skip Unity's normal preferences save.
            var sync = typeof(EditorPrefs).GetMethod("Sync", BindingFlags.Static | BindingFlags.NonPublic)
                       ?? throw new MissingMethodException("UnityEditor.EditorPrefs.Sync");
            EditorPrefs.SetString(backupsKey, JsonUtility.ToJson(updated));
            sync.Invoke(null, null);
            catalog = updated;
            if (this == Project && updated.entries.Length == 1)
                EditorApplication.update += CheckForStaleSelections;
        }

        void CheckForStaleSelections()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextCheck)
                return;

            nextCheck = now + 2;
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPlaying
                || EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;
            // The test runner can remain in Edit Mode briefly after preparing an override.
            if (IsPrepared && ConduitToolRunner.HasOutstandingWork)
                return;
            Restore();
        }

        internal void RestoreIfInEditMode()
        {
            if (IsPrepared && !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
                Restore();
        }

        internal void Restore()
        {
            if (IsPrepared)
                SessionState.EraseBool(activeKey);

            try
            {
                RecoverSelections();
                recoveryWarningShown = false;
            }
            catch (Exception exception)
            {
                if (!recoveryWarningShown)
                    ConduitDiagnostics.Warn($"Could not restore the Game View resolution: {exception.Message}");
                recoveryWarningShown = true;
            }
        }

        void RecoverSelections()
        {
            if (Backups.entries.Length == 0)
                return;

            var views = Resources.FindObjectsOfTypeAll(ConduitGameView.GameViewType);
            var activeGroup = GameViewPresets.CurrentGroup;
            foreach (var history in Backups.Groups)
            {
                int slot = (int)history.Key;
                var presets = new GameViewPresets(history.Key);
                int count = presets.Count;
                foreach (EditorWindow view in views)
                {
                    var indices = GameViewPresets.SelectedIndices(view);
                    if (slot >= indices.Length || indices[slot] < 0 || indices[slot] >= count)
                        continue;
                    var selected = presets.Read(indices[slot]);
                    var backup = history.FirstOrDefault(b => b.marker.Matches(selected));
                    if (backup == null)
                        continue;
                    int original = presets.Find(backup.original, backup.index);
                    if (original < 0)
                        continue;
                    if (history.Key == activeGroup)
                        GameViewPresets.Select(view, original);
                    else
                        indices[slot] = original;
                }
            }
        }
    }
}
