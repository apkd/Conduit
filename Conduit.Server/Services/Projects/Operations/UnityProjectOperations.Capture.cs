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
        bool adjustDeltaTime,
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

        if (action == RecordAction.Wait)
            return await WaitForRecordingAsync(
                (command, token) => EnqueueAsync(projectPath, command, token),
                clientWaits?.ReplyAfter ?? UnityToolTimeouts.ForCommand(BridgeCommandKind.Record),
                timeProvider,
                ct
            );

        string[] args = action switch
        {
            RecordAction.Status => ["action=status"],
            RecordAction.Stop => ["action=stop"],
            RecordAction.Start => BuildRecordArgs(target, durationSeconds, adjustDeltaTime, frameRate, resolutionScale, format, crf, audio),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        return await EnqueueAsync(projectPath, new() { CommandType = BridgeCommandTypes.RecordSession, Args = args }, ct);
    }

    internal static string[] BuildRecordArgs(
        string target,
        double? durationSeconds,
        bool adjustDeltaTime,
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
        $"adjust_delta_time={(adjustDeltaTime ? "true" : "false")}",
        $"frame_rate={frameRate.ToString(CultureInfo.InvariantCulture)}",
        $"resolution_scale={resolutionScale.ToString(CultureInfo.InvariantCulture)}",
        $"format={format}",
        $"crf={crf.ToString(CultureInfo.InvariantCulture)}",
        $"audio={(audio ? "true" : "false")}",
    ];

    internal static async Task<ToolExecutionResult> WaitForRecordingAsync(
        Func<BridgeCommand, CT, Task<ToolExecutionResult>> submit, TimeSpan replyAfter, TimeProvider clock, CT ct)
    {
        using var deadline = new CancellationTokenSource(replyAfter, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        RecordingPoll? last = null;
        try
        {
            while (true)
            {
                // only the snapshot holds the project queue, so stop and game-state changes can run between polls.
                var result = await submit(new()
                {
                    CommandType = BridgeCommandTypes.RecordSession,
                    Target = last?.Id,
                    Args = ["action=poll"],
                }, wait.Token);

                if (result.Outcome == ToolOutcome.Cancelled)
                    wait.Token.ThrowIfCancellationRequested();
                if (result.Outcome != ToolOutcome.Success)
                    return result;

                var status = JsonSerializer.Deserialize(result.ReturnValue!, ConduitJsonContext.Default.RecordingPoll)
                    ?? throw new InvalidOperationException("Missing recording status.");
                if (last != null && last.Id != status.Id)
                    return new() { Outcome = ToolOutcome.Exception, Diagnostic = "The recording was replaced during the wait." };
                if (!status.Pending)
                    return ToolExecutionResult.Success("", status.Message);

                last = status;
                await Task.Delay(TimeSpan.FromSeconds(1), clock, wait.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var progress = last?.Message ?? "Waiting for recording status.";
            return ToolExecutionResult.Success("", $"{progress}\nCall record with action=wait again to continue waiting.");
        }
    }
}

sealed record RecordingPoll(string Id, bool Pending, string Message);
