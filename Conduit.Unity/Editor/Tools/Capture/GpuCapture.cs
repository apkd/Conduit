#nullable enable

using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    /// <summary>Allocates and fills the render textures that captures are read from.</summary>
    static class GpuCapture
    {
        /// <summary>Allocates a render target for capture staging.</summary>
        internal static RenderTexture CreateStagingTexture(
            int width,
            int height,
            int depth = 0,
            RenderTextureReadWrite readWrite = RenderTextureReadWrite.sRGB)
        {
            var texture = new RenderTexture(
                width,
                height,
                depth,
                RenderTextureFormat.ARGB32,
                readWrite
            )
            {
                hideFlags = HideFlags.HideAndDontSave,
                antiAliasing = 1,
                useMipMap = false,
                autoGenerateMips = false,
            };
            try
            {
                if (texture.Create())
                    return texture;

                throw new InvalidOperationException(
                    $"Unity could not allocate a {width}×{height} capture render texture."
                );
            }
            catch
            {
                Object.DestroyImmediate(texture);
                throw;
            }
        }

        /// <summary>Copies a texture without changing the caller's active render target.</summary>
        internal static void Copy(Texture source, RenderTexture destination, bool flipVertically)
        {
            var previousActive = RenderTexture.active;
            try
            {
                Graphics.Blit(
                    source,
                    destination,
                    flipVertically ? new(1f, -1f) : Vector2.one,
                    flipVertically ? new(0f, 1f) : Vector2.zero
                );
            }
            finally
            {
                RenderTexture.active = previousActive;
            }
        }
    }
}
