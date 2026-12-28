#nullable enable

using System;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ConduitGameView
    {
        const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        internal static readonly Type? GameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        static readonly Func<EditorWindow?>? getMainPlayModeView = typeof(EditorWindow).Assembly
                .GetType("UnityEditor.PlayModeView")
                ?.GetMethod("GetMainPlayModeView", StaticMembers)
                ?.CreateDelegate(typeof(Func<EditorWindow>))
            as Func<EditorWindow>;
        static readonly Func<EditorWindow?>? getMaximizedWindow = typeof(EditorWindow).Assembly
                .GetType("UnityEditor.WindowLayout")
                ?.GetMethod("GetMaximizedWindow", StaticMembers)
                ?.CreateDelegate(typeof(Func<EditorWindow>))
            as Func<EditorWindow>;

        /// <summary>The open Game or Simulator view that had the focus last.</summary>
        internal static EditorWindow? Main => getMainPlayModeView?.Invoke() is { } view && view != null ? view : null;

        internal static void PrepareForPlayMode()
        {
            ConduitGameViewFocus.Prepare();
            ConduitGameViewResolution.Prepare();
            ConduitGameViewAudio.Prepare();
        }

        internal static bool IsOtherWindowMaximized()
            => getMaximizedWindow?.Invoke() is { } window
               && GameViewType?.IsInstanceOfType(window) != true;

        internal static EditorWindow FindOrOpen()
        {
            if (GameViewType is null)
                throw new TypeLoadException("UnityEditor.GameView");

            var existingGameView = GameViewType.IsInstanceOfType(Main) ? Main : null;
            foreach (var candidate in Resources.FindObjectsOfTypeAll(GameViewType))
                if (candidate is EditorWindow gameView && gameView != null)
                {
                    if (ConduitEditorWindowDocking.IsDockedInMainWindow(gameView))
                        return gameView;

                    existingGameView ??= gameView;
                }

            // a floating view plays just as well. docking it would change the user's layout for good.
            if (existingGameView != null)
                return existingGameView;

            var target = ConduitEditorWindowDocking.FindPreferredMainDockTarget(GameViewType);
            if (target is null)
                throw new InvalidOperationException(
                    "Could not find a docked main-editor window for the Game View."
                );

            var createdGameView = ScriptableObject.CreateInstance(GameViewType) as EditorWindow
                                  ?? throw new InvalidOperationException("Could not create the Unity Game View.");
            try
            {
                ConduitEditorWindowDocking.DockAsTab(createdGameView, target);
                return createdGameView;
            }
            catch
            {
                createdGameView.Close();
                throw;
            }
        }
    }
}
