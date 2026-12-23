using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;

namespace Conduit;

public sealed partial class UnityBridgeClientTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task InterruptedCommandsNameAnEditorThatExited(bool exits, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        var log = UnityEditorLogProbe.GetRestartLogPath(project);
        using var editor = UnityRestartAndPreflightPolicyTests.StartWaitingEditor(project, log);
        try
        {
            await using var services = CreateServices(project);
            await using var bridge = await FakeFifoBridge.StartAsync(project, editor.Id);
            bridge.EditorLogPath = log;
            bridge.ReplyAfterAck = request =>
            {
                if (request["command"]?["command_type"]?.GetValue<string>() != BridgeCommandTypes.DiscardScenes)
                    return BridgeCommandResult.Success("""{"unity_version":"test"}""");
                if (!exits)
                    return null;

                File.WriteAllText(log, "Working\nCaught fatal signal - signo:6\n");
                editor.Kill();
                editor.WaitForExit();
                return null;
            };

            var result = await services.GetRequiredService<UnityProjectOperations>().DiscardScenesAsync(project, null, ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
            await Assert.That(result.Diagnostic!.Contains($"process {editor.Id} exited")).IsEqualTo(exits);
            await Assert.That(result.Diagnostic!.Contains("signo:6")).IsEqualTo(exits);
        }
        finally
        {
            editor.StandardInput.Close();
            await editor.WaitForExitAsync(ct);
            Directory.Delete(project, recursive: true);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RepeatedCommandDoesNotReachAReplacementEditor(bool replaced, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        try
        {
            await using var services = CreateServices(project);
            await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue);
            int writes = 0;
            bridge.ReplyAfterAck = request =>
            {
                if (request["command"]?["command_type"]?.GetValue<string>() != BridgeCommandTypes.FromJsonOverwrite)
                    return BridgeCommandResult.Success("""{"unity_version":"test"}""");
                if (++writes > 1)
                    return BridgeCommandResult.Success("Applied");
                if (replaced)
                    bridge.EditorProcessId--;
                return null;
            };

            var result = await services.GetRequiredService<UnityProjectOperations>()
                .FromJsonOverwriteAsync(project, "Assets/Settings.asset", """{"speed":1}""", ct);
            await Assert.That(result.Outcome).IsEqualTo(replaced ? ToolOutcome.NotConnected : ToolOutcome.Success);
            await Assert.That(writes).IsEqualTo(replaced ? 1 : 2);
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Test]
    [Arguments(BridgeCommandTypes.RefreshAssetDatabase, "refreshed, but the ")]
    [Arguments(BridgeCommandTypes.PlayMode, "blocked because the ")]
    public async Task CompileFailuresListTheErrorsFromTheEditorLog(string commandType, string reason, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        const string error = "Assets/Broken.cs(3,21): error CS0029: Cannot implicitly convert type 'string' to 'int'";
        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        var log = UnityEditorLogProbe.GetRestartLogPath(project);
        try
        {
            File.WriteAllText(log, $"## Script Compilation Error\n{error}\n");
            await using var services = CreateServices(project);
            await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue);
            bridge.EditorLogPath = log;
            bridge.ReplyAfterAck = request => request["command"]?["command_type"]?.GetValue<string>() == commandType
                ? new() { outcome = ToolOutcome.CompileError, diagnostic = reason + BridgeContract.CompileErrorEnding }
                : BridgeCommandResult.Success("""{"unity_version":"test"}""");

            var operations = services.GetRequiredService<UnityProjectOperations>();
            var result = commandType == BridgeCommandTypes.PlayMode
                ? await operations.EnterPlayModeAsync(project, paused: null, ct)
                : await operations.RefreshAssetDatabaseAsync(project, ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.CompileError);
            await Assert.That(result.Diagnostic!).StartsWith(reason);
            await Assert.That(result.Diagnostic!).EndsWith(error);
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Test]
    public async Task ClosedInputCancelsRunningCallsAndEndsTheServer(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource();
        try
        {
            await using var bridge = await FakeFifoBridge.StartAsync(project, int.MaxValue);
            bridge.ReplyAfterAck = request =>
            {
                if (request["command"]?["command_type"]?.GetValue<string>() != BridgeCommandTypes.RunTestsEditMode)
                    return BridgeCommandResult.Success("""{"unity_version":"test"}""");

                running.TrySetResult();
                exited.Task.Wait(ct);
                return null;
            };
            using var server = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "conduit"))
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var output = Task.WhenAll(server.StandardOutput.ReadToEndAsync(ct), server.StandardError.ReadToEndAsync(ct));
            try
            {
                await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");
                await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
                await server.StandardInput.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"arguments":{"projectPath":"{{{project}}}"},"name":"run_tests_editmode"}}""");
                await Task.WhenAny(running.Task, output).WaitAsync(ct);
                await Assert.That(running.Task.IsCompleted).IsTrue();
                server.StandardInput.Close();
                await server.WaitForExitAsync(ct);
                await Assert.That(server.ExitCode).IsEqualTo(0);
            }
            finally
            {
                server.Kill();
                exited.TrySetResult();
                await output;
            }
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    static ServiceProvider CreateServices(string project) => new ServiceCollection()
        .AddLogging()
        .AddSingleton<IHostApplicationLifetime, ApplicationLifetime>()
        .AddSingleton(new ConduitOptions { StateDirectoryPath = project })
        .AddSingleton(TimeProvider.System)
        .AddSingleton<RecentProjectStore>()
        .AddSingleton<UnityProjectRegistry>()
        .AddSingleton<UnityPlayerDiscovery>()
        .AddSingleton<UnityBridgeClient>()
        .AddSingleton<SnippetCompiler>()
        .AddSingleton<DetourCompiler>()
        .AddSingleton<UnityProjectEnvironmentInspector>()
        .AddSingleton<UnityEditorProcessController>()
        .AddSingleton<UnitySceneReloadPromptRecovery>()
        .AddSingleton<UnityProjectOperations>()
        .BuildServiceProvider();
}
