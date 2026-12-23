#nullable enable

using System;
using UnityEditor;
using UnityEngine;
using Preset = Conduit.GameViewPresets.Preset;

namespace Conduit
{
    // Unity shares one preset file between all projects, and saved layouts refer to presets by index.
    // Resizing the selected preset in memory leaves both alone, while an added preset could not be removed safely.
    [InitializeOnLoad]
    static class ConduitGameViewResolution
    {
        // session state survives the domain reloads on both sides of play mode
        const string ChangeKey = "Conduit.GameViewResolution.Change";

        [Serializable]
        sealed class Change
        {
            public GameViewSizeGroupType group;
            public int index;
            public Preset original;
            public Preset lowered;
        }

        static ConduitGameViewResolution()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredEditMode)
                    Restore();
            };
            EditorApplication.quitting += Restore;

            // Unity recreates its built-in presets on every script reload
            if (IsPrepared)
                AssemblyReloadEvents.afterAssemblyReload += () => Lower(Current);
        }

        internal static bool IsPrepared => SessionState.GetString(ChangeKey, "") != "";
        static Change Current => JsonUtility.FromJson<Change>(SessionState.GetString(ChangeKey, ""));

        internal static void Prepare()
        {
            var settings = ConduitSettings.instance;
            if (settings.LowResolutionPlayMode)
                Prepare(settings.PlayModeResolution);
        }

        internal static void Prepare(Vector2Int resolution)
        {
            if (IsPrepared)
                return;

            try
            {
                int index = GameViewPresets.SelectedIndex(ConduitGameView.FindOrOpen());
                var group = GameViewPresets.CurrentGroup;
                var original = GameViewPresets.Read(group, index);
                var lowered = original.Resize(resolution);

                // the size of the Remote preset follows the connected device
                if (original.Equals(lowered) || GameViewPresets.IsRemote(group, index))
                    return;

                var change = new Change { group = group, index = index, original = original, lowered = lowered };
                SessionState.SetString(ChangeKey, JsonUtility.ToJson(change));
                Lower(change);
            }
            catch (Exception exception)
            {
                Restore();
                ConduitDiagnostics.Warn($"Could not lower the Game View resolution: {exception.Message}");
            }
        }

        static void Lower(Change change)
            => GameViewPresets.Replace(change.group, change.index, change.original, change.lowered);

        internal static void RestoreIfInEditMode()
        {
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
                Restore();
        }

        internal static void Restore()
        {
            if (!IsPrepared)
                return;

            var change = Current;
            SessionState.EraseString(ChangeKey);
            try
            {
                // the user can remove presets during play mode, which moves the later ones
                if (GameViewPresets.Find(change.group, change.index, change.lowered) is not { } index)
                    return;

                // other code can save all presets during play mode, including a lowered custom one
                bool saved = GameViewPresets.IsCustom(change.group, index) && GameViewPresets.MatchesFile();
                GameViewPresets.Replace(change.group, index, change.lowered, change.original);
                if (saved)
                    GameViewPresets.Save();
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Warn($"Could not restore the Game View resolution: {exception.Message}");
            }
        }
    }
}
