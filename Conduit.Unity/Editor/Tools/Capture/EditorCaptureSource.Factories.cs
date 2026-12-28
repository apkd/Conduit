#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Conduit
{
    abstract partial class EditorCaptureSource : IDisposable
    {
        /// <summary>
        /// Returns the current image of the Game view, even if its tab is hidden.
        /// A running game draws a visible Game view in every frame. In all other cases this draws it.
        /// </summary>
        /// <returns>Null without an open Game view, or if this Unity version cannot draw it directly.</returns>
        internal static RenderTexture? DrawGameView()
        {
            if (ConduitGameView.Main is not { } view)
                return null;

            if (EditorApplication.isPlaying && !EditorApplication.isPaused && GetSelectedHost(view) != null
                && GetGameViewTexture(view) is { } drawn && IsUsable(drawn))
                return drawn;

            if (renderPlayModeViewCameras == null || playModeViewDisplayProperty == null || playModeViewGizmosProperty == null)
                return null;

            // a hidden view still has the size from when it was last visible
            if (ConduitGameView.GameViewType!.IsInstanceOfType(view) && gameViewRenderSizeProperty?.GetValue(view) is Vector2 size)
                playModeViewSizeProperty?.SetValue(view, size);
            // outside of a repaint, this only prepares the texture
            var clear = !EditorApplication.isPlaying;
            var texture = playModeViewRenderMethod?.Invoke(view, new object[] { Vector2.zero, clear }) as RenderTexture;
            if (!IsUsable(texture))
                return null;

            renderPlayModeViewCameras(
                texture!,
                (int)playModeViewDisplayProperty.GetValue(view)!,
                Vector2.zero,
                (bool)playModeViewGizmosProperty.GetValue(view)!,
                true
            );
            return texture;
        }

        static async Task<EditorCaptureSource> CreateGameViewAsync()
        {
            if (ConduitGameView.GameViewType == null || playModeViewType == null)
                throw new InvalidOperationException("`game_view` capture is not supported in this Unity version.");

            var initialState = EditorWindowState.Capture();
            var window = ConduitGameView.Main;
            if (window == null)
                window = ConduitEditorWindowDocking.CreateDockedTab(ConduitGameView.GameViewType);

            if (window == null)
                throw new InvalidOperationException("Could not find or create the Game View window.");

            return await CreateRenderedTextureSourceAsync(
                "game_view",
                window,
                initialState,
                () => GetGameViewTexture(window),
                ShouldFlipGameViewTexture()
            );
        }

        static async Task<EditorCaptureSource> CreateSceneViewAsync()
        {
            var initialState = EditorWindowState.Capture();
            var window = SceneView.lastActiveSceneView;
            if (window == null)
                window = FindOpenWindow(typeof(SceneView)) as SceneView;

            if (window == null)
                window = (SceneView)ConduitEditorWindowDocking.CreateDockedTab(typeof(SceneView));

            if (window == null)
                throw new InvalidOperationException("Could not find or create the Scene View window.");

            return await CreateWindowAsync(
                window,
                "scene_view",
                initialState
            );
        }

        static async Task<EditorCaptureSource> CreateRenderedTextureSourceAsync(
            string target,
            EditorWindow window,
            EditorWindowState initialState,
            Func<RenderTexture?> getTexture,
            bool flipVertically)
        {
            var previousTab = initialState.GetTabToRestore(window);
            bool ownsWindow = !initialState.Contains(window);
            try
            {
                ConduitEditorWindowDocking.EnsureCanShow(window, target);
                var texture = await GetRenderedTextureAsync(window, target, getTexture);
                return new RenderedTextureSource(
                    target,
                    window,
                    texture.width,
                    texture.height,
                    getTexture,
                    flipVertically,
                    previousTab,
                    ownsWindow
                );
            }
            catch
            {
                RestoreWindowState(window, previousTab, ownsWindow);
                throw;
            }
        }

        static async Task<EditorCaptureSource> CreateWindowAsync(string target)
        {
            var initialState = EditorWindowState.Capture();
            var window = ConduitSearchUtility.ResolveWindow(target);
            return await CreateWindowAsync(
                window,
                ConduitSearchUtility.GetEditorWindowDisplayName(window),
                initialState
            );
        }

        static async Task<EditorCaptureSource> CreateWindowAsync(
            EditorWindow window,
            string displayName,
            EditorWindowState initialState)
        {
            var previousTab = initialState.GetTabToRestore(window);
            bool ownsWindow = !initialState.Contains(window);
            try
            {
                ConduitEditorWindowDocking.EnsureCanShow(window, displayName);
                window.ShowTab();
                window.Repaint();
                await WaitForNextEditorUpdateAsync();
                await WaitForNextEditorUpdateAsync();

                var parent = GetParent(window)
                             ?? throw new InvalidOperationException(
                                 $"The \"{window.titleContent.text}\" window has no host view."
                             );
                float scale = GetBackingScaleFactor(parent);
                int width = Mathf.Max(1, Mathf.RoundToInt(window.position.width * scale));
                int height = Mathf.Max(1, Mathf.RoundToInt(window.position.height * scale));
                return new EditorWindowSource(
                    displayName,
                    window,
                    width,
                    height,
                    CreateGrabPixelsDelegate(parent),
                    previousTab,
                    ownsWindow
                );
            }
            catch
            {
                RestoreWindowState(window, previousTab, ownsWindow);
                throw;
            }
        }

        static async Task<RenderTexture> GetRenderedTextureAsync(
            EditorWindow window,
            string target,
            Func<RenderTexture?> getTexture)
        {
            // hidden dock tabs can retain a valid but stale render texture
            window.ShowTab();
            for (int attempt = 0; attempt < 2; ++attempt)
            {
                window.Repaint();
                await WaitForNextEditorUpdateAsync();
                var texture = getTexture();
                if (IsUsable(texture))
                    return texture!;
            }

            throw new InvalidOperationException($"Unity did not expose a rendered texture for `{target}`.");
        }

    }
}
