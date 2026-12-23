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
        static async Task<string> CaptureEditorViewAsync(string target)
        {
            EnsureCanRenderScreenshot(target);
            using var source = await EditorCaptureSource.CreateAsync(target);
            var output = await SaveLiveEditorSourceAsync(source, source.Target);
            return $"{output.Prefix} image captured: {output.RelativePath}";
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
