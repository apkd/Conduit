using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Conduit;

static class SnippetCompilationEngine
{
    static readonly CSharpParseOptions parseOptions = new(LanguageVersion.Preview);
    // a one-tree snippet spends more on worker scheduling than it saves in parallel binding
    static readonly CSharpCompilationOptions debugCompilationOptions = CreateCompilationOptions(OptimizationLevel.Debug)
        .WithConcurrentBuild(false);
    static readonly CSharpCompilationOptions releaseCompilationOptions = CreateCompilationOptions(OptimizationLevel.Release);
    static readonly EmitOptions emitOptions = new(debugInformationFormat: DebugInformationFormat.PortablePdb);

    internal static Output Compile(
        string typeName,
        string sourceFileName,
        SnippetParseResult parsed,
        MetadataReference[] references,
        IReadOnlyList<string> defaultUsingDirectives,
        List<string> inferredNamespaces,
        ConcurrentDictionary<string, string[]>? namespaceCache = null,
        CancellationToken ct = default,
        OperationTiming? timing = null)
    {
        SnippetEntryPoint entry;
        SyntaxTree tree;
        using (timing?.Measure("parse"))
        {
            entry = SnippetEntryPoint.Analyze(parsed.Body, parseOptions);
            tree = Parse();
        }
        var compilation = CreateCompilation(
            "ConduitSnippet_",
            tree,
            references,
            debugCompilationOptions
        );
        int retries = 0;
        int attempt = 0;
        Output output;
        while (true)
        {
            using (timing?.Measure($"emit_{++attempt}"))
                output = Emit(compilation, ct);
            if (output.AssemblyBytes is not null)
                return output;

            if (entry.AmbiguousAwait && output.Diagnostics.Any(SnippetEntryPoint.IsUnboundAwait))
                entry = entry with { Async = true, AmbiguousAwait = false };
            else
            {
                if (retries == 2)
                    break;
                using var inference = timing?.Measure("namespace_inference");
                var inferred = SnippetNamespaceInference.InferNamespaces(
                    output.Diagnostics,
                    references,
                    inferredNamespaces,
                    namespaceCache
                );
                if (inferred.Count == 0)
                    break;
                inferredNamespaces.AddRange(inferred);
                retries++;
            }

            using var reparse = timing?.Measure("parse");
            var nextTree = Parse();
            compilation = compilation.ReplaceSyntaxTree(tree, nextTree);
            tree = nextTree;
        }

        using var hints = timing?.Measure("diagnostics");
        return output with
        {
            Errors = FormatDiagnostics(
                output.Diagnostics,
                DiagnosticSeverity.Error,
                new SnippetDiagnosticHints(compilation, ct).Format
            ),
        };

        SyntaxTree Parse() => CSharpSyntaxTree.ParseText(
            SnippetSourceBuilder.BuildSource(
                typeName,
                sourceFileName,
                parsed with { Body = entry.Body },
                defaultUsingDirectives,
                inferredNamespaces,
                entry.Async,
                entry.ReturnsValue
            ),
            parseOptions,
            sourceFileName,
            Encoding.UTF8,
            ct
        );
    }

    internal static Output Emit(
        string assemblyNamePrefix,
        string source,
        string sourceFileName,
        IEnumerable<MetadataReference> references,
        OptimizationLevel optimizationLevel)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            source,
            parseOptions,
            sourceFileName,
            Encoding.UTF8
        );
        var compilation = CreateCompilation(
            assemblyNamePrefix,
            syntaxTree,
            references,
            optimizationLevel == OptimizationLevel.Release
                ? releaseCompilationOptions
                : debugCompilationOptions
        );
        return Emit(compilation, default);
    }

    static CSharpCompilation CreateCompilation(
        string assemblyNamePrefix,
        SyntaxTree syntaxTree,
        IEnumerable<MetadataReference> references,
        CSharpCompilationOptions options) =>
        CSharpCompilation.Create(
            assemblyNamePrefix + Guid.NewGuid().ToString("N"),
            [syntaxTree],
            references,
            options
        );

    // a failing emit costs about as much as GetDiagnostics, and a successful one would bind twice after a preflight
    static Output Emit(CSharpCompilation compilation, CancellationToken ct)
    {
        using var assembly = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(
            assembly,
            pdb,
            options: emitOptions,
            cancellationToken: ct
        );
        return new(
            emit.Diagnostics,
            emit.Success ? assembly.ToArray() : null,
            emit.Success ? pdb.ToArray() : null
        );
    }

    static CSharpCompilationOptions CreateCompilationOptions(OptimizationLevel optimizationLevel)
        => new(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: optimizationLevel,
            allowUnsafe: true,
            nullableContextOptions: NullableContextOptions.Enable
        );

    internal static bool HasErrors(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.Any(static value => value.Severity == DiagnosticSeverity.Error);

    internal static bool HasAnyError(
        IEnumerable<Diagnostic> diagnostics,
        string firstId,
        string secondId)
    {
        foreach (var diagnostic in diagnostics)
            if (diagnostic.Severity == DiagnosticSeverity.Error
                && (diagnostic.Id == firstId || diagnostic.Id == secondId))
                return true;

        return false;
    }

    internal static string FormatDiagnostics(
        IEnumerable<Diagnostic> diagnostics,
        DiagnosticSeverity severity,
        Func<Diagnostic, string>? format = null) =>
        string.Join(
            "\n",
            diagnostics
                .Where(value => value.Severity == severity)
                .OrderBy(static value => value.Location.SourceSpan.Start)
                .Select(format ?? (static value => value.ToString()))
        );

    internal readonly record struct Output(
        IEnumerable<Diagnostic> Diagnostics,
        byte[]? AssemblyBytes,
        byte[]? PdbBytes,
        string? Errors = null);
}
