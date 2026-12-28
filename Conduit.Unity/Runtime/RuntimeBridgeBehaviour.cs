#nullable enable

#if MODULE_IMAGECONVERSION && MODULE_SCREENCAPTURE
using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
#endif
using Unity.Profiling;
using UnityEngine;

namespace Conduit.Runtime
{
    sealed class RuntimeBridgeBehaviour : MonoBehaviour
    {
        RuntimeBridgeEndpoint? endpoint;
        ProfilerMarker marker;
        float quitAt;

        void Awake()
        {
            // bridge requests must keep advancing when the Development player is unfocused
            Application.runInBackground = true;
            endpoint = new();
            marker = new($"Conduit.Player.{endpoint.SessionInstanceId}");
            endpoint.Start();
        }

        void Update()
        {
            marker.Begin();
            marker.End();
            endpoint?.Pump();
            if (quitAt > 0 && Time.realtimeSinceStartup >= quitAt)
                Application.Quit();
        }

        void OnApplicationQuit() => StopEndpoint();

        void OnDestroy() => StopEndpoint();

        void StopEndpoint()
        {
            var stopping = endpoint;
            endpoint = null;
            stopping?.Dispose();
        }

        internal void RequestQuit() => quitAt = Time.realtimeSinceStartup + 0.5f;

#if MODULE_IMAGECONVERSION && MODULE_SCREENCAPTURE
        internal Task<RenderTexture> CaptureScreenshotAsync(CancellationToken ct)
        {
            var completion = new TaskCompletionSource<RenderTexture>();
            StartCoroutine(CaptureScreenshotAtEndOfFrame(completion, ct));
            return completion.Task;
        }

        static IEnumerator CaptureScreenshotAtEndOfFrame(
            TaskCompletionSource<RenderTexture> completion,
            CancellationToken ct)
        {
            yield return new WaitForEndOfFrame();
            if (ct.IsCancellationRequested)
            {
                completion.TrySetCanceled();
                yield break;
            }

            try
            {
                completion.TrySetResult(RuntimeScreenshotCommand.CaptureScreen());
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }
#endif
    }
}
