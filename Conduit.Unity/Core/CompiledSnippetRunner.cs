#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    /// <summary>Loads and invokes server-compiled execute-code artifacts.</summary>
    static class CompiledSnippetRunner
    {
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
                var assembly = CompiledAssembly.Load(
                    decode(assemblyArtifact),
                    pdb == null ? null : decode(pdb)
                );
                var generatedTypeName = typeName ?? string.Empty;
                var type = assembly.GetType(generatedTypeName, throwOnError: true)
                           ?? throw new TypeLoadException($"Generated snippet type '{generatedTypeName}' was not found.");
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
            try
            {
                var snippet = Load(artifacts, typeName, requestedDisplayName, decode);
                displayName = snippet.DisplayName;
                timings?.Split(BridgePhase.Load);
                ct.ThrowIfCancellationRequested();
                var value = snippet.Method.Invoke(null, new object[] { ct });
                timings?.Split(BridgePhase.Invoke);
                if (value is Task<object> resultTask)
                {
                    value = await resultTask;
                    timings?.Split(BridgePhase.Await);
                }
                else if (value is Task task)
                {
                    await task;
                    timings?.Split(BridgePhase.Await);
                    value = task.GetType()
                        .GetProperty("Result", BindingFlags.Instance | BindingFlags.Public)
                        ?.GetValue(task, null);
                }

                return new()
                {
                    display_name = displayName,
                    return_value = BridgeValueFormatter.Format(value),
                };
            }
            catch (Exception exception)
            {
                exception = BridgeExceptionFormatter.UnwrapTargetInvocationException(exception);
                if (exception is OperationCanceledException)
                    ct.ThrowIfCancellationRequested();
                var result = BridgeCommandResult.FromException(exception);
                result.display_name = displayName;
                return result;
            }
        }
    }
}
