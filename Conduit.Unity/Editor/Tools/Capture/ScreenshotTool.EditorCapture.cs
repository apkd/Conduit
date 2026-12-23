#nullable enable

using System;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    static partial class ScreenshotTool
    {
        /// <summary>Whether a screenshot selected another tab, which can hide a view that is being recorded.</summary>
        internal static bool ShowsOtherTab { get; private set; }

        static async Task<string> CaptureEditorViewAsync(string target)
        {
            EnsureCanRenderScreenshot(target);
            ShowsOtherTab = true;
            try
            {
                using var source = await EditorCaptureSource.CreateAsync(target);
                var output = await SaveLiveEditorSourceAsync(source, source.Target);
                return $"{output.Prefix} image captured: {output.RelativePath}";
            }
            finally
            {
                ShowsOtherTab = false;
            }
        }

        static async Task<ScreenshotOutputPath> SaveLiveEditorSourceAsync(
            EditorCaptureSource source,
            string prefix)
        {
            var staging = GpuCapture.CreateStagingTexture(
                source.Width,
                source.Height,
                readWrite: source.CaptureReadWrite
            );
            try
            {
                if (!source.TryCapture(staging, out var diagnostic))
                    throw new InvalidOperationException(diagnostic);

                var output = AllocateOutputPath(
                    ConduitAssetPathUtility.GetProjectRootPath(),
                    prefix
                );
                try
                {
                    await GpuCapture.SavePreparedJpegAsync(staging, output.AbsolutePath);
                    return output;
                }
                catch
                {
                    File.Delete(output.AbsolutePath);
                    throw;
                }
            }
            finally
            {
                staging.Release();
                Object.DestroyImmediate(staging);
            }
        }

    }
}
