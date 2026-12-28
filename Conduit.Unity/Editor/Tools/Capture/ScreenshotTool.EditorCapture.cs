#nullable enable

using System;
using System.Threading.Tasks;
using UnityEngine;

namespace Conduit
{
    static partial class ScreenshotTool
    {
        /// <summary>Whether a screenshot selected another tab, which can hide a view that is being recorded.</summary>
        internal static bool ShowsOtherTab { get; private set; }

        static async Task<string> CaptureEditorViewAsync(string target)
        {
            EnsureCanRenderScreenshot(target);
            if (string.Equals(target, "game_view", StringComparison.OrdinalIgnoreCase)
                && EditorCaptureSource.DrawGameView() is { } gameView)
                return await SaveTextureAsync(gameView, "game_view", EditorCaptureSource.ShouldFlipGameViewTexture());

            RenderTexture snapshot;
            string name;
            ShowsOtherTab = true;
            try
            {
                // the user's tab comes back before the image is encoded
                using var source = await EditorCaptureSource.CreateAsync(target);
                name = source.Target;
                snapshot = TakeSnapshot(source);
            }
            finally
            {
                ShowsOtherTab = false;
            }
            return (await SaveAndDestroyAsync(snapshot, name)).Report;
        }

        static RenderTexture TakeSnapshot(EditorCaptureSource source)
        {
            var snapshot = GpuCapture.CreateStagingTexture(
                source.Width,
                source.Height,
                readWrite: source.CaptureReadWrite
            );
            try
            {
                return source.TryCapture(snapshot, out var diagnostic)
                    ? snapshot
                    : throw new InvalidOperationException(diagnostic);
            }
            catch
            {
                Destroy(snapshot);
                throw;
            }
        }

    }
}
