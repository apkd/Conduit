#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Conduit.Runtime
{
    static class RuntimeScreenshotCommand
    {
#if !MODULE_IMAGECONVERSION && !MODULE_SCREENCAPTURE
        const string ScreenshotModuleUnavailableDiagnostic =
            "`screenshot` needs the Unity modules `com.unity.modules.imageconversion` and " +
            "`com.unity.modules.screencapture`, which are not enabled in this project. " +
            "Ask the user for permission to enable them.";
#elif !MODULE_IMAGECONVERSION
        const string ScreenshotModuleUnavailableDiagnostic =
            "ERROR: Unity built-in module `com.unity.modules.imageconversion` is not enabled in this project. " +
            "Ask the user for permission to enable the module so that the `screenshot` tool can be used.";
#elif !MODULE_SCREENCAPTURE
        const string ScreenshotModuleUnavailableDiagnostic =
            "ERROR: Unity built-in module `com.unity.modules.screencapture` is not enabled in this project. " +
            "Ask the user for permission to enable the module so that the `screenshot` tool can be used.";
#endif
        internal static Task<BridgeCommandResult> ExecuteAsync(
            string? target,
            CancellationToken ct)
        {
#if !(MODULE_IMAGECONVERSION && MODULE_SCREENCAPTURE)
            return Task.FromResult(
                new BridgeCommandResult
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = ScreenshotModuleUnavailableDiagnostic,
                }
            );
#else
            return CaptureScreenshotAsync(target, ct);
#endif
        }

#if MODULE_IMAGECONVERSION && MODULE_SCREENCAPTURE
        static async Task<BridgeCommandResult> CaptureScreenshotAsync(
            string? target,
            CancellationToken ct)
        {
            var normalized = target?.Trim() ?? string.Empty;
            if (normalized.Length > 0
                && normalized is not ("game_view" or "player" or "screen")
                && !normalized.StartsWith("eid:", StringComparison.OrdinalIgnoreCase)
                && !normalized.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
                && normalized[0] != '/')
            {
                return new()
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = $"Screenshot target '{normalized}' is unavailable in a player.",
                };
            }

            if (Application.isBatchMode
                || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                return new()
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = "Player screenshots require an interactive Unity player with a graphics device.",
                };
            }

            RenderTexture capture;
            if (normalized.StartsWith("eid:", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/", StringComparison.Ordinal))
            {
                var resolved = ConduitRuntimeSearch.ResolveOne(normalized);
                var camera = resolved as Camera ?? resolved.AsGameObject()?.GetComponent<Camera>();
                if (camera == null)
                    throw new InvalidOperationException($"Screenshot target '{normalized}' is not a camera.");
                capture = CaptureCamera(camera);
            }
            else
                capture = await RuntimeBridgeBootstrap.CaptureScreenshotAsync(ct);

            try
            {
                uint width = (uint)capture.width, height = (uint)capture.height;
                return new()
                {
                    return_value = "Player image captured.",
                    artifacts = new[]
                    {
                        await GpuReadback.EncodeAsync(capture, NextFrameAsync, pixels => EncodePng(pixels, width, height)),
                    },
                };
            }
            finally
            {
                RenderTexture.ReleaseTemporary(capture);
            }
        }

        static async Task NextFrameAsync() => await Awaitable.NextFrameAsync();

        static BridgeArtifact EncodePng(NativeArray<byte> pixels, uint width, uint height)
        {
            var bytes = pixels.AsSpan();
            for (var alpha = 3; alpha < bytes.Length; alpha += 4)
                bytes[alpha] = byte.MaxValue; // a camera can leave the background transparent

            using var png = ImageConversion.EncodeNativeArrayToPNG(pixels, GraphicsFormat.R8G8B8A8_UNorm, width, height);
            return BridgeArtifact.FromBytes($"player-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png", "image/png", png.ToArray());
        }

        /// <summary>Copies the finished frame. Works only at the end of a frame.</summary>
        internal static RenderTexture CaptureScreen()
        {
            var screen = RenderTexture.GetTemporary(Screen.width, Screen.height, 0);
            ScreenCapture.CaptureScreenshotIntoRenderTexture(screen);
            if (!SystemInfo.graphicsUVStartsAtTop)
                return screen;

            // with these graphics APIs, the copy is upside down
            var upright = RenderTexture.GetTemporary(screen.descriptor);
            var previousActive = RenderTexture.active;
            Graphics.Blit(screen, upright, new Vector2(1f, -1f), new Vector2(0f, 1f));
            RenderTexture.active = previousActive;
            RenderTexture.ReleaseTemporary(screen);
            return upright;
        }

        static RenderTexture CaptureCamera(Camera camera)
        {
            var renderTexture = RenderTexture.GetTemporary(Math.Max(1, Screen.width), Math.Max(1, Screen.height), 24);
            var previousTarget = camera.targetTexture;
            var previousActive = RenderTexture.active;
            try
            {
                camera.targetTexture = renderTexture;
                camera.Render();
                return renderTexture;
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
            }
        }
#endif
    }
}
