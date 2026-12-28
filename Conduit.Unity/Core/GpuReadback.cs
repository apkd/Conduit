#nullable enable

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Conduit
{
    /// <summary>Reads render textures so that a running game shows no hitch.</summary>
    static class GpuReadback
    {
        // unity copies each finished request on the render thread, and the main thread can wait for that.
        // bigger requests take several times longer per byte.
        const int MaxStripBytes = 2 << 20;
        static readonly TimeSpan patience = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Passes the RGBA pixels of a texture to <paramref name="encode"/> on a worker thread.
        /// The texture must not change until then.
        /// </summary>
        internal static async Task<T> EncodeAsync<T>(RenderTexture source, Func<Task> nextUpdate, Func<NativeArray<byte>, T> encode)
        {
            int rowBytes = source.width * 4, height = source.height;
            // the first write to new memory is slow, and so is its release. workers do both.
            var strips = await RunOnWorkerAsync(() => Allocate(rowBytes, height), nextUpdate);
            try
            {
                if (!SystemInfo.supportsAsyncGPUReadback || !await TryReadAsync(source, strips, nextUpdate))
                    Read(source, strips);

                return await RunOnWorkerAsync(() =>
                {
                    using var pixels = new NativeArray<byte>(rowBytes * height, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                    var offset = 0;
                    foreach (var strip in strips)
                    {
                        strip.CopyTo(pixels.GetSubArray(offset, strip.Length));
                        offset += strip.Length;
                    }
                    return encode(pixels);
                }, nextUpdate);
            }
            finally
            {
                _ = Task.Run(() => Array.ForEach(strips, strip => strip.Dispose()));
            }
        }

        /// <summary>Continues in the first update after the work. An idle Editor would take longer to notice the end.</summary>
        static async Task<T> RunOnWorkerAsync<T>(Func<T> work, Func<Task> nextUpdate)
        {
            var running = Task.Run(work);
            while (!running.IsCompleted)
                await nextUpdate();
            return await running;
        }

        static NativeArray<byte>[] Allocate(int rowBytes, int height)
        {
            var stripRows = Math.Max(1, MaxStripBytes / rowBytes);
            var strips = new NativeArray<byte>[(height + stripRows - 1) / stripRows];
            for (var index = 0; index < strips.Length; index++)
                strips[index] = new(Math.Min(stripRows, height - index * stripRows) * rowBytes, Allocator.Persistent);
            return strips;
        }

        /// <summary>Requests one strip per update. Returns false if the graphics API rejects a request, which some do.</summary>
        static async Task<bool> TryReadAsync(RenderTexture source, NativeArray<byte>[] strips, Func<Task> nextUpdate)
        {
            var clock = Stopwatch.StartNew();
            int width = source.width, row = 0, pending = 0;
            var failed = false;
            for (var index = 0; index < strips.Length && !failed; index++)
            {
                var rows = strips[index].Length / (width * 4);
                AsyncGPUReadback.RequestIntoNativeArray(
                    ref strips[index], source, 0, 0, width, row, rows, 0, 1, TextureFormat.RGBA32, Complete);
                row += rows;
                pending++;
                await ContinueAsync();
            }
            while (pending > 0 && clock.Elapsed < patience)
                await ContinueAsync();
            if (pending > 0)
                AsyncGPUReadback.WaitAllRequests();
            return pending == 0 && !failed;

            Task ContinueAsync()
            {
                // unity only notices a finished request when it submits more work. an idle Editor has none.
                GL.Flush();
                // updates can take seconds, for example while the monitor is off. such an Editor gets the rest at once.
                return clock.Elapsed < patience ? nextUpdate() : Task.CompletedTask;
            }

            void Complete(AsyncGPUReadbackRequest request)
            {
                pending--;
                failed |= request.hasError;
            }
        }

        /// <summary>Blocks the main thread until the GPU has finished. For graphics APIs without a working readback.</summary>
        static void Read(RenderTexture source, NativeArray<byte>[] strips)
        {
            var previousActive = RenderTexture.active;
            var texture = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = source;
                texture.ReadPixels(new(0f, 0f, source.width, source.height), 0, 0);
                var pixels = texture.GetRawTextureData<byte>();
                var offset = 0;
                foreach (var strip in strips)
                {
                    pixels.GetSubArray(offset, strip.Length).CopyTo(strip);
                    offset += strip.Length;
                }
            }
            finally
            {
                RenderTexture.active = previousActive;
                Object.DestroyImmediate(texture);
            }
        }
    }
}
