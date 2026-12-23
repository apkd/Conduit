using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace Conduit;

sealed class SnippetCompilerWarmup(ILogger<SnippetCompilerWarmup> logger) : BackgroundService
{
    // On a single-core host, Roslyn must not occupy the only worker handling MCP initialization.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(
            () => WarmUp(stoppingToken),
            stoppingToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    unsafe void WarmUp(CancellationToken ct)
    {
        try
        {
            BundledAssemblies.LoadAll();

            // CoreLib stays loaded for the process lifetime, even in a single-file publish.
            if (!typeof(object).Assembly.TryGetRawMetadata(out var metadata, out var length))
                return;

            using var core = AssemblyMetadata.Create(ModuleMetadata.CreateFromMetadata((nint)metadata, length));
            var result = SnippetCompilationEngine.Compile(
                "Warmup",
                "Warmup.cs",
                ConduitCodeParser.Parse("""
                    await Task.Yield();
                    return Array.ConvertAll(new[] { 1, 2 }, n => new StringBuilder().Append(n * 2).ToString());
                    """),
                [core.GetReference()],
                ["using System;", "using System.Threading.Tasks;"],
                [],
                ct: ct
            );
            if (result.AssemblyBytes is null)
                logger.ZLogDebug($"Snippet compiler warm-up failed: {SnippetCompilationEngine.FormatDiagnostics(result.Diagnostics, DiagnosticSeverity.Error)}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.ZLogDebug($"Snippet compiler warm-up failed.", exception);
        }
    }
}
