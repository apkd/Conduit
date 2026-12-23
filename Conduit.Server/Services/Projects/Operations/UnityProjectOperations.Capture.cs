using System.Globalization;
using System.Text.Json;
using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations
{
    public Task<ToolExecutionResult> ScreenshotAsync(string projectPath, string target, CT ct)
        => EnqueueAsync(
            projectPath: projectPath,
            command: new() { CommandType = BridgeCommandTypes.Screenshot, Target = target },
            ct: ct
        );

    public async Task<ToolExecutionResult> RecordAsync(
        string projectPath,
        RecordAction action,
        string target,
        double? durationSeconds,
        bool? adjustDeltaTime,
        int frameRate,
        float resolutionScale,
        string format,
        int crf,
        bool audio,
        CT ct
    )
    {
        if (PlayerSelector.TryParse(BridgeTarget.Normalize(projectPath), out _))
            return new() { Outcome = ToolOutcome.Exception, Diagnostic = "Recording requires the Unity Editor." };

        if (action is RecordAction.Wait or RecordAction.Stop)
            return await WaitForRecordingAsync(
                (command, token) => EnqueueAsync(projectPath, command, token),
                clientWaits?.ReplyAfter ?? UnityToolTimeouts.RecordingWait,
                timeProvider,
                ct,
                stop: action == RecordAction.Stop
            );

        string[] args = action switch
        {
            RecordAction.Status => ["action=status"],
            RecordAction.Start => BuildRecordArgs(target, durationSeconds, adjustDeltaTime, frameRate, resolutionScale, format, crf, audio),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        return await EnqueueAsync(projectPath, new() { CommandType = BridgeCommandTypes.RecordSession, Args = args }, ct);
    }

    internal static string[] BuildRecordArgs(
        string target,
        double? durationSeconds,
        bool? adjustDeltaTime,
        int frameRate,
        float resolutionScale,
        string format,
        int crf,
        bool audio
    ) =>
    [
        "action=start",
        $"target={target}",
        $"duration_seconds={durationSeconds?.ToString(CultureInfo.InvariantCulture)}",
        $"adjust_delta_time={adjustDeltaTime?.ToString().ToLowerInvariant()}",
        $"frame_rate={frameRate.ToString(CultureInfo.InvariantCulture)}",
        $"resolution_scale={resolutionScale.ToString(CultureInfo.InvariantCulture)}",
        $"format={format}",
        $"crf={crf.ToString(CultureInfo.InvariantCulture)}",
        $"audio={(audio ? "true" : "false")}",
    ];

    internal static async Task<ToolExecutionResult> WaitForRecordingAsync(
        Func<BridgeCommand, CT, Task<ToolExecutionResult>> submit, TimeSpan replyAfter, TimeProvider clock, CT ct, bool stop = false)
    {
        using var deadline = new CancellationTokenSource(replyAfter, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        RecordingPoll? last = null;
        ToolExecutionResult? stopResult = null;
        try
        {
            while (true)
            {
                // Only snapshots hold the project queue. Never repeat the stop against a newer recording.
                var requestStop = stop && last == null;
                var result = await submit(new()
                {
                    CommandType = BridgeCommandTypes.RecordSession,
                    Target = last?.Id,
                    Args = requestStop ? ["action=stop", "poll"] : ["action=poll"],
                }, wait.Token);

                if (result.Outcome == ToolOutcome.Cancelled)
                    wait.Token.ThrowIfCancellationRequested();
                if (result.Outcome != ToolOutcome.Success)
                    return Reply(result);

                if (requestStop)
                {
                    if (result.ReturnValue is not ['{', ..])
                        return result; // Older Editors wait for completion and return plain text.
                    stopResult = result;
                }

                var status = JsonSerializer.Deserialize(result.ReturnValue!, ConduitJsonContext.Default.RecordingPoll)
                    ?? throw new InvalidOperationException("Missing recording status.");
                if (last != null && last.Id != status.Id)
                    return Reply(new() { Outcome = ToolOutcome.Exception, Diagnostic = "The recording was replaced during the wait." });
                if (!status.Pending)
                    return Reply(result, status.Message);

                last = status;
                await Task.Delay(TimeSpan.FromSeconds(1), clock, wait.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            if (stop && last == null)
                return ToolExecutionResult.Timeout(replyAfter, "Unity did not confirm the stop. Check `action=status` before you try again.");
            var progress = last?.Message ?? "Waiting for recording status.";
            return Reply(stopResult ?? new(), $"{progress}\nCall `record` with `action=wait` again to continue waiting.");
        }

        // only the initial stop collects logs, even if a later poll reports an encoder failure
        ToolExecutionResult Reply(ToolExecutionResult result, string? message = null) => new()
        {
            Outcome = result.Outcome,
            DisplayName = result.DisplayName,
            ReturnValue = message ?? result.ReturnValue,
            Exception = result.Exception,
            Diagnostic = result.Diagnostic ?? stopResult?.Diagnostic,
            Logs = result.Logs ?? stopResult?.Logs,
            BackgroundLogs = stopResult?.BackgroundLogs ?? result.BackgroundLogs,
        };
    }
}

sealed record RecordingPoll(string Id, bool Pending, string Message);
