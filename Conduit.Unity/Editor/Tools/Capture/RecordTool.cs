#nullable enable

using System;
using System.Threading.Tasks;
using UnityEngine;

namespace Conduit
{
    /// <summary>Translates bridge commands to the same Editor recording used by C# callers.</summary>
    static class RecordTool
    {
        internal static bool IsRecording => ConduitRecorder.IsRecording;

        internal static async Task<BridgeCommandResult> ExecuteAsync(PendingOperationState operation)
        {
            var args = operation.Args;
            switch (args.Length == 0 ? null : args[0])
            {
                case "action=start":
                    if (!string.IsNullOrEmpty(operation.Target))
                        return BridgeCommandResult.Error("Use `Conduit.RecordingProvider.ShouldCaptureFrame` instead of `captureWhen`.");
                    var settings = RecordSettings.Parse(args);
                    var limit = settings.LimitOpenEnded();
                    var started = (await ConduitRecorder.StartAsync(settings)).ToString();
                    return BridgeCommandResult.Success(limit == null ? started : $"{started}\n{limit}");

                case "action=status":
                    return BridgeCommandResult.Success(ConduitRecorder.Status.ToString());

                case "action=stop":
                    if (args.Length > 1 && args[1] == "poll")
                        return Report(ConduitRecorder.RequestStop(), poll: true);
                    return Report(await ConduitRecorder.StopAsync());

                case "action=poll":
                    return Report(ConduitRecorder.Observe(operation.Target), poll: true);

                default:
                    return BridgeCommandResult.Error("Expected a recording action.");
            }
        }

        static BridgeCommandResult Report(RecordingStatus status, bool poll = false)
        {
            var message = status.ToString();
            if (status.State == RecordingState.Failed)
                return BridgeCommandResult.Error(message);

            return BridgeCommandResult.Success(poll
                ? JsonUtility.ToJson(new Observation { id = status.Id!, pending = status.IsActive, message = message })
                : message);
        }

        internal static string? BuildStatusLine()
        {
            if (!IsRecording)
                return null;

            var status = ConduitRecorder.Status;
            var line = FormattableString.Invariant(
                $"Recording: {status.Target} -> {status.Path} ({status.State}, {status.OutputSeconds:0.0}s, skipped: {status.SkippedFrames})");
            return status.Reason == null ? line : $"{line} {status.Reason}";
        }

        [Serializable]
        sealed class Observation
        {
            public string id = string.Empty;
            public bool pending;
            public string message = string.Empty;
        }
    }
}
