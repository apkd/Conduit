#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Conduit
{
    /// <summary>Loads and invokes server-compiled execute-code artifacts.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class CompiledSnippetRunner
    {
        const int MaxNestedAwaitables = 16;
        static readonly Dictionary<string, (MethodInfo Method, string DisplayName)> snippets
            = new(StringComparer.OrdinalIgnoreCase);

        static (MethodInfo Method, string DisplayName) Load(
            BridgeArtifact[] artifacts,
            string? typeName,
            string? requestedDisplayName,
            Func<BridgeArtifact, byte[]> decode)
        {
            BridgeArtifact? assemblyArtifact = null;
            BridgeArtifact? pdb = null;
            foreach (var artifact in artifacts)
            {
                if (artifact.name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    assemblyArtifact ??= artifact;
                else if (artifact.name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    pdb ??= artifact;
            }

            if (assemblyArtifact == null)
                throw new InvalidOperationException("The MCP server did not provide a compiled snippet assembly.");

            if (!snippets.TryGetValue(assemblyArtifact.sha256, out var snippet))
            {
                var assembly = ScriptAssemblies.Load(
                    decode(assemblyArtifact),
                    pdb == null ? null : decode(pdb)
                );
                var generatedTypeName = typeName ?? string.Empty;
                var type = assembly.GetType(generatedTypeName, throwOnError: true)
                           ?? throw new TypeLoadException($"Generated snippet type `{generatedTypeName}` was not found.");
                var method = type.GetMethod(
                    "Execute",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
                ) ?? throw new MissingMethodException(type.FullName, "Execute");
                snippet = (method, requestedDisplayName ?? assemblyArtifact.name);
                snippets[assemblyArtifact.sha256] = snippet;
            }

            return snippet;
        }

        internal static async Task<BridgeCommandResult> ExecuteAsync(
            BridgeArtifact[] artifacts,
            string? typeName,
            string? requestedDisplayName,
            Func<BridgeArtifact, byte[]> decode,
            CancellationToken ct = default,
            BridgeTimings? timings = null)
        {
            var displayName = requestedDisplayName;
            var watchdog = SnippetWatchdog.Start(ct);
            try
            {
                var snippet = Load(artifacts, typeName, requestedDisplayName, decode);
                displayName = snippet.DisplayName;
                timings?.Split(BridgePhase.Load);
                ct.ThrowIfCancellationRequested();
                var value = snippet.Method.Invoke(null, new object[] { ct });
                timings?.Split(BridgePhase.Invoke);
                // async snippets wrap their result in a task, so a returned task needs a second pass.
                for (var depth = 0; SnippetResultAwaiter.TryCreate(value, out var pending); depth++)
                {
                    if (depth == MaxNestedAwaitables)
                        throw new InvalidOperationException("The snippet returned a task that contains itself, or too many nested tasks.");

                    try
                    {
                        value = await pending;
                    }
                    finally
                    {
                        await Awaitable.MainThreadAsync(); // ConfigureAwait(false) continues on a worker thread.
                    }
                    timings?.Split(BridgePhase.Await);
                }

                var text = BridgeValueFormatter.Format(value);
                watchdog.Finish();
                return new() { display_name = displayName, return_value = text };
            }
            catch (Exception exception)
            {
                watchdog.Finish();
                exception = BridgeExceptionFormatter.UnwrapTargetInvocationException(exception);
                if (exception is OperationCanceledException)
                    ct.ThrowIfCancellationRequested();
                var result = BridgeCommandResult.FromException(exception);
                if (ThreadAborter.IsAbort(exception) && ct.IsCancellationRequested)
                {
                    result.outcome = ToolOutcome.Cancelled;
                    result.diagnostic = "MCP stopped the cancelled snippet, because it kept Unity's main thread busy. Its changes so far remain.";
                }
                result.display_name = displayName;
                return result;
            }
        }
    }
}
