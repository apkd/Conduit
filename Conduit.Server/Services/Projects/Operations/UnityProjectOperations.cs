using System;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations(
    UnityProjectRegistry projectRegistry,
    UnityPlayerDiscovery playerDiscovery,
    UnityBridgeClient bridgeClient,
    SnippetCompiler snippetCompiler,
    DetourCompiler detourCompiler,
    UnityProjectEnvironmentInspector environmentInspector,
    UnityEditorProcessController processController,
    UnitySceneReloadPromptRecovery sceneReloadPromptRecovery,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory,
    ConduitOptions options)
{
    static readonly TimeSpan recentReachablePreflightBypassWindow = TimeSpan.FromSeconds(10);
    static readonly Regex assetDatabaseRefreshCallPattern = new(
        @"\b(?:[A-Za-z_][A-Za-z0-9_]*\s*\.\s*)?AssetDatabase\s*\.\s*Refresh\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    internal static readonly string AssetDatabaseRefreshDiagnostic =
        "`AssetDatabase.Refresh` should not be called via `execute_code`. Use the `refresh_asset_database` tool instead.";

    internal const string ReflectValidModes =
        "types, classes, structs, enums, interfaces, delegates, members, fields, properties, methods, constructors";

    internal static readonly string ReflectMissingModeDiagnostic =
        $"`reflect` requires a mode. Valid modes: {ReflectValidModes}.";

    readonly ILogger<UnityProjectOperations> logger = loggerFactory.CreateLogger<UnityProjectOperations>();

    readonly ProjectCommandQueues queues = new(timeProvider);

    readonly ProjectSingleFlight<ToolExecutionResult> restartOperations = new();
    readonly RestartConfirmations confirmations = new(timeProvider);
    OperationTiming? StartTiming(string tool) => options.Timings is { } writer ? new(writer, tool) : null;
    readonly ClientOperationWaits? clientWaits = options.ClientSideTimeout is { } timeout
        ? new(timeout, timeProvider, applicationLifetime.ApplicationStopping) : null;

    readonly RefreshAssetDatabaseRecoveryCoordinator refreshAssetDatabaseRecoveryCoordinator
        = new(bridgeClient, projectRegistry, environmentInspector, sceneReloadPromptRecovery, loggerFactory.CreateLogger<RefreshAssetDatabaseRecoveryCoordinator>());

    internal string? GetIdleCloseDiagnostic(string projectPath)
    {
        string target = BridgeTarget.Normalize(projectPath);
        return PlayerSelector.TryParse(target, out _)
            ? null
            : environmentInspector.TryReadIdleCloseDiagnostic(target);
    }

    public Task<ToolExecutionResult> RestartAsync(
        string projectPath,
        IReadOnlyList<string>? editorArguments,
        IReadOnlyDictionary<string, string?>? environmentVariables,
        CT ct
    ) => RestartAsync(projectPath, editorArguments, environmentVariables, ct, default);

    internal Task<ToolExecutionResult> RestartAsync(
        string projectPath,
        IReadOnlyList<string>? editorArguments,
        IReadOnlyDictionary<string, string?>? environmentVariables,
        CT ct,
        RestartCaller caller
    )
    {
        var target = BridgeTarget.Normalize(projectPath);
        if (PlayerSelector.TryParse(target, out _))
            return EnqueueAsync(target, new() { CommandType = BridgeCommandTypes.Restart }, ct);
        var key = RestartConfirmations.Key(target, editorArguments, environmentVariables, caller);
        return confirmations.RunAsync(key, ct, Execute);

        Task<ToolExecutionResult> Execute(RestartTarget? confirmed)
        {
            if (clientWaits == null)
                return Start(ct);
            return clientWaits.RunAsync(key, token => Task.Run(() => Start(token)),
                () => processController.DescribeRestart(target, includeTail: true)
                      ?? EditorLogProgress.Report(target, "Restarting", environmentInspector.GetRestartLogPath(target)),
                ct, retry: result => result.Outcome == ToolOutcome.Timeout);

            Task<ToolExecutionResult> Start(CT token) => restartOperations.RunAsync(target,
                (path, lifetime) => processController.RestartAsync(path, true, editorArguments, environmentVariables, lifetime,
                    StartTiming(BridgeCommandTypes.Restart), confirmed, ct),
                applicationLifetime.ApplicationStopping, token);
        }
    }

    public Task<ToolExecutionResult> EnterPlayModeAsync(string projectPath, bool? paused, CT ct)
        => EnqueueAsync(
            projectPath: projectPath,
            command: new()
            {
                CommandType = BridgeCommandTypes.PlayMode,
                Args = paused is { } value ? [$"paused={(value ? "true" : "false")}"] : [],
            },
            ct: ct
        );

    public Task<ToolExecutionResult> EnterEditModeAsync(string projectPath, CT ct)
        => EnqueueAsync(
            projectPath: projectPath,
            command: new() { CommandType = BridgeCommandTypes.EditMode },
            ct: ct
        );
}
