#nullable enable

using System;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    [InitializeOnLoad]
    static class ConduitGameViewAudio
    {
        // session state survives the domain reloads on both sides of play mode
        const string ActiveStateKey = "Conduit.GameViewAudio.Active";
        // unity saves the mute button, so a crash in play mode would leave every later session silent
        internal static readonly string MutedKey = "Conduit.GameViewAudio.Muted." + Hash128.Compute(Application.dataPath);

        static ConduitGameViewAudio()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.quitting += Restore;
            RestoreAfterCrash();
        }

        internal static bool IsPrepared => SessionState.GetBool(ActiveStateKey, false);

        internal static void Prepare()
            => Prepare(ConduitSettings.instance.MuteAudioInPlayMode);

        internal static void Prepare(bool enabled)
        {
            if (!enabled || IsPrepared || EditorUtility.audioMasterMute)
                return;

            try
            {
                ConduitEditorPrefs.SetDurable(MutedKey, "1");
                SessionState.SetBool(ActiveStateKey, true);
                EditorUtility.audioMasterMute = true;
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Warn($"Could not mute Play Mode audio: {exception.Message}");
            }
        }

        internal static void RestoreAfterCrash()
        {
            if (!IsPrepared)
                Restore();
        }

        internal static void RestoreIfInEditMode()
        {
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
                Restore();
        }

        internal static void Restore()
        {
            if (!EditorPrefs.HasKey(MutedKey))
                return;

            EditorUtility.audioMasterMute = false;
            SessionState.EraseBool(ActiveStateKey);
            EditorPrefs.DeleteKey(MutedKey);
        }

        static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredEditMode)
                Restore();
        }
    }
}
