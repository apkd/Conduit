using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Conduit;

/// <summary>Compiles execute-code snippets against assemblies loaded by a Unity target.</summary>
public sealed partial class SnippetCompiler(UnityBridgeClient bridgeClient)
{
    // every caller has its own deadline, so the shared request only needs to outlive them
    static readonly TimeSpan referenceCommandTimeout = UnityToolTimeouts.ForCommand(BridgeCommandKind.ExecuteCode);
    const int MaximumCachedSnippets = 500;
    static readonly string[] playerUsingDirectives =
    [
        "using System;",
        "using System.Collections.Generic;",
        "using System.IO;",
        "using System.Linq;",
        "using System.Threading.Tasks;",
        "using UnityEngine;",
        "using Object = UnityEngine.Object;",
        "using Reflect = Conduit.ConduitReflect;",
        "using static Conduit.Runtime.ConduitRuntimeSearch;",
    ];

    // only cold reference construction is serialized; cache hits and compilation do not take this lock.
    readonly object referenceSharingGate = new();
    readonly ConcurrentDictionary<string, ReferenceFlight> referenceFlights
        = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> downloadedReferences
        = new(StringComparer.OrdinalIgnoreCase);

    static readonly string[] editorUsingDirectives =
    [
        "using System;",
        "using System.Collections.Generic;",
        "using System.IO;",
        "using System.Linq;",
        "using System.Threading.Tasks;",
        "using UnityEditor;",
        "using UnityEngine;",
        "using Object = UnityEngine.Object;",
        "using Reflect = Conduit.ConduitReflect;",
        "using static Conduit.ConduitSearch;",
    ];

    internal static IReadOnlyList<string> GetDefaultUsingDirectives(string target) =>
        PlayerSelector.TryParse(target, out _) ? playerUsingDirectives : editorUsingDirectives;

    internal async Task<SnippetCompilation> CompileAsync(
        string target,
        string snippet,
        CancellationToken ct,
        OperationTiming? timing = null)
    {
        CompilationReferencePaths references;
        using (timing?.Measure("references"))
            references = await GetReferencePathsAsync(target, ct);
        if (references.Failure is { } referenceFailure)
            return SnippetCompilation.FromFailure(referenceFailure);

        var snippetRoot = GetSnippetRoot(target, references.PreserveSnippets);
        var sessionCache = references.ReferenceSet!;
        var cache = sessionCache.Scripts.GetCompilationCache(snippetRoot);
        using (timing?.Measure("compiler_queue"))
            await cache.Gate.WaitAsync(ct);
        try
        {
            var source = snippet;
            string? requestedFileName = null;
            CachedScript? script = null;
            if (TryParseScriptFileName(snippet, out var named))
            {
                if (await LoadScriptAsync(cache, snippetRoot, named, ct) is not { } loadedScript)
                    return SnippetCompilation.FromFailure(
                        CompileError($"Snippet '{snippet}' was not found in the current target session.")
                    );
                if (loadedScript.ExecuteCodeCompilation is { } namedCompilation)
                {
                    if (timing != null)
                        timing.Category = "cached";
                    return SnippetCompilation.Success(namedCompilation);
                }

                script = loadedScript;
                source = script.Source;
                requestedFileName = named;
            }

            if (requestedFileName is null && cache.BySource.TryGetValue(source, out var cached))
            {
                if (timing != null)
                    timing.Category = "cached";
                return SnippetCompilation.Success(cached);
            }

            if (timing != null)
                timing.Category = Interlocked.Exchange(ref sessionCache.Scripts.Measured, 1) == 0 ? "session_first" : "warm";

            var artifactId = ReserveArtifactId(cache, snippetRoot);
            var sourceFileName = requestedFileName ?? artifactId + ".cs";
            var typeName = "SnippetHost_" + artifactId;
            var fullTypeName = $"{SnippetSourceBuilder.Namespace}.{typeName}";
            script ??= new(source);
            if (requestedFileName is null)
            {
                // the caches only save time. an Editor script is read back from its file, a player script is not.
                if (cache.BySource.Count >= MaximumCachedSnippets)
                {
                    cache.BySource.Clear();
                    foreach (var cachedScript in cache.ScriptsByName.Values)
                        cachedScript.ExecuteCodeCompilation = null;
                }
                if (snippetRoot is not null && cache.ScriptsByName.Count >= MaximumCachedSnippets)
                    cache.ScriptsByName.Clear();
                cache.ScriptsByName[sourceFileName] = script;
                if (snippetRoot is not null)
                {
                    using var write = timing?.Measure("artifacts");
                    await File.WriteAllTextAsync(Path.Combine(snippetRoot, sourceFileName), source, ct);
                }
            }

            SnippetParseResult parsed;
            try
            {
                using var parse = timing?.Measure("parse");
                parsed = ConduitCodeParser.Parse(source);
            }
            catch (SnippetParseException exception)
            {
                return SnippetCompilation.FromFailure(CompileError(exception.Message));
            }

            var inferredNamespaces = new List<string>();
            var compile = Compile(sessionCache);
            // Unity loads some assemblies only when code first uses them
            if (compile.Diagnostics.Any(static value => value.Id is "CS0103" or "CS0234" or "CS0246")
                && await FindNewReferencesAsync(target, sessionCache, ct) is { } extended)
            {
                inferredNamespaces.Clear();
                compile = Compile(extended);
            }

            if (compile.AssemblyBytes is null)
            {
                var errors = compile.Errors!;
                if (inferredNamespaces.Count > 0)
                    errors = $"Retried with inferred namespaces: {string.Join(", ", inferredNamespaces)}.\n{errors}";

                return SnippetCompilation.FromFailure(
                    new()
                    {
                        Outcome = ToolOutcome.CompileError,
                        Diagnostic = errors,
                    }
                );
            }

            var warnings = SnippetCompilationEngine.FormatDiagnostics(
                compile.Diagnostics,
                DiagnosticSeverity.Warning
            );
            using var artifacts = timing?.Measure("artifacts");
            var compiled = new CompiledSnippet(
                references.SessionInstanceId,
                sourceFileName,
                fullTypeName,
                await CreateArtifactAsync(
                    target,
                    artifactId + ".dll",
                    "application/vnd.microsoft.portable-executable",
                    references.PreserveSnippets,
                    compile.AssemblyBytes!,
                    ct
                ),
                await CreateArtifactAsync(
                    target,
                    artifactId + ".pdb",
                    "application/vnd.microsoft.portable-pdb",
                    references.PreserveSnippets,
                    compile.PdbBytes!,
                    ct
                ),
                warnings.Length == 0 ? null : warnings
            );
            if (requestedFileName is null)
                cache.BySource[source] = compiled;
            script.ExecuteCodeCompilation = compiled;
            return SnippetCompilation.Success(compiled);

            SnippetCompilationEngine.Output Compile(CompilationReferenceSet set) =>
                SnippetCompilationEngine.Compile(
                    typeName,
                    sourceFileName,
                    parsed,
                    set.References,
                    GetDefaultUsingDirectives(target),
                    inferredNamespaces,
                    set.NamespaceCandidates,
                    ct,
                    timing
                );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return SnippetCompilation.FromFailure(
                ToolExecutionResult.FromException(
                    exception,
                    string.Empty,
                    "The MCP server could not compile the snippet."
                )
            );
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    static ToolExecutionResult CompileError(string diagnostic) =>
        new()
        {
            Outcome = ToolOutcome.CompileError,
            Diagnostic = diagnostic,
        };

    internal sealed class ScriptCache
    {
        internal int Measured;
        readonly ConcurrentDictionary<string, TargetCompilationCache> compilationCaches
            = new(StringComparer.Ordinal);

        internal TargetCompilationCache GetCompilationCache(string? snippetRoot) =>
            compilationCaches.GetOrAdd(
                snippetRoot ?? string.Empty,
                static (_, root) => new(GetHighestArtifactId(root)),
                snippetRoot
            );
    }

    sealed class ReferenceFlight
    {
        internal Task<CompilationReferencePaths>? Task { get; set; }
        internal volatile CompilationReferenceSet? References;
    }

    // execute_code and detour share one sequence within each session storage root.
    internal sealed class TargetCompilationCache(int nextArtifactId)
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal int NextArtifactId { get; set; } = nextArtifactId;
        internal Dictionary<string, CompiledSnippet> BySource { get; } = new(StringComparer.Ordinal);
        // player targets cannot read project files, so generated scripts live here for the Unity session.
        // editor scripts keep each tool's cached result tied to the source text that produced it.
        internal Dictionary<string, CachedScript> ScriptsByName { get; } = new(StringComparer.Ordinal);
    }

    internal sealed class CachedScript(string source)
    {
        internal string Source { get; } = source;
        internal CompiledSnippet? ExecuteCodeCompilation { get; set; }
        internal SourceArtifact? DetourArtifact { get; set; }
    }

    readonly record struct ReferenceFetchBatchResult(
        Dictionary<string, string>? Paths,
        BridgeProjectHandshake? SessionHandshake,
        ToolExecutionResult? Failure)
    {
        internal static ReferenceFetchBatchResult Succeeded(Dictionary<string, string> paths) =>
            new(paths, null, null);

        internal static ReferenceFetchBatchResult SessionChanged(BridgeProjectHandshake handshake) =>
            new(null, handshake, null);

        internal static ReferenceFetchBatchResult Failed(ToolExecutionResult failure) =>
            new(null, null, failure);
    }
}
