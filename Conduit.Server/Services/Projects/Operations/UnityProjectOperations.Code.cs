using System.Globalization;
using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations
{
    public Task<ToolExecutionResult> ExecuteCodeAsync(string projectPath, string snippet, CT ct)
    {
        if (CallsAssetDatabaseRefresh(snippet))
        {
            return Task.FromResult(
                new ToolExecutionResult
                {
                    Outcome = ToolOutcome.Exception,
                    Diagnostic = AssetDatabaseRefreshDiagnostic,
                }
            );
        }

        return EnqueueAsync(projectPath, new() { CommandType = BridgeCommandTypes.ExecuteCode, Snippet = snippet }, ct);
    }

    internal static bool CallsAssetDatabaseRefresh(string? snippet) =>
        !string.IsNullOrEmpty(snippet) && assetDatabaseRefreshCallPattern.IsMatch(snippet);

    public Task<ToolExecutionResult> DetourAsync(
        string projectPath,
        string methodName,
        string replacementBody,
        CT ct) => EnqueueAsync(projectPath, new() { CommandType = BridgeCommandTypes.Detour, Target = methodName, Snippet = replacementBody }, ct);

    async Task<(BridgeCommand? Command, string? SessionInstanceId, string? Warning, ToolExecutionResult? Failure)> CompileCommandAsync(
        string target, BridgeCommand input, CT ct, OperationTiming? timing)
    {
        if (input.CommandType == BridgeCommandTypes.Detour)
        {
            var detour = await detourCompiler.PrepareAsync(target, input.Target!, input.Snippet!, ct);
            return (detour.Command, detour.SessionInstanceId, detour.Warning, detour.Failure);
        }

        var snippet = await snippetCompiler.CompileAsync(target, input.Snippet!, ct, timing);
        var compiled = snippet.Compilation;
        return (compiled?.ToCommand(), compiled?.SessionInstanceId, compiled?.Warning, snippet.Failure);
    }

    ToolExecutionResult ResolveCompilationFailure(string target, ToolExecutionResult failure)
        => failure.Outcome is ToolOutcome.NotConnected or ToolOutcome.Timeout
           && GetIdleCloseDiagnostic(target) is { } diagnostic
            ? ToolExecutionResult.NotConnected(target, diagnostic)
            : failure;

    public Task<ToolExecutionResult> ViewBurstAsmAsync(
        string projectPath, string target, string? cpu, string? view, string? find, bool regex, int? limit, CT ct)
        => EnqueueAsync(
            projectPath: projectPath,
            command: new()
            {
                CommandType = BridgeCommandTypes.ViewBurstAsm,
                Target = target,
                Args =
                [
                    cpu ?? string.Empty,
                    view ?? string.Empty,
                    find ?? string.Empty,
                    regex ? "true" : "false",
                    limit?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ],
            },
            ct: ct
        );

    public Task<ToolExecutionResult> ReflectAsync(string projectPath, string mode, string? type, string? member, CT ct)
    {
        if (ValidateReflectRequest(mode) is { } validationResult)
            return Task.FromResult(validationResult);

        return EnqueueAsync(
            projectPath: projectPath,
            command: new()
            {
                CommandType = BridgeCommandTypes.Reflect,
                Args = [mode, type ?? string.Empty, member ?? string.Empty],
            },
            ct: ct
        );
    }

    internal static ToolExecutionResult? ValidateReflectRequest(string mode)
        => string.IsNullOrWhiteSpace(mode)
            ? new()
            {
                Outcome = ToolOutcome.Exception,
                Diagnostic = ReflectMissingModeDiagnostic,
            }
            : null;

    /// <summary>Requests a metadata outline or managed method IL from the Editor or a Mono player.</summary>
    /// <param name="projectPath">Project path or connected player selector.</param>
    /// <param name="target">Type or member selector, such as Game.Agent::Update(float) or int::GetHashCode().</param>
    /// <param name="ct">Cancellation for the queued request.</param>
    public Task<ToolExecutionResult> ViewIlAsync(string projectPath, string target, CT ct)
        => EnqueueAsync(
            projectPath: projectPath,
            command: new() { CommandType = BridgeCommandTypes.ViewIl, Target = target },
            ct: ct
        );
}
