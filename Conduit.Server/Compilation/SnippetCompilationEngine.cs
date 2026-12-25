using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace Conduit;

static class SnippetCompilationEngine
{
    static readonly CSharpParseOptions parseOptions = new(LanguageVersion.Preview);
    // Unity's class libraries lack types the compiler needs for records, init accessors and required members.
    static readonly (string TypeName, SyntaxTree Tree)[] polyfills =
    [
        CreatePolyfill("System.Runtime.CompilerServices", "IsExternalInit"),
        CreatePolyfill("System.Runtime.CompilerServices", "RequiredMemberAttribute"),
        CreatePolyfill(
            "System.Runtime.CompilerServices",
            "CompilerFeatureRequiredAttribute",
            "public CompilerFeatureRequiredAttribute(string featureName) { }"
        ),
        CreatePolyfill("System.Diagnostics.CodeAnalysis", "SetsRequiredMembersAttribute"),
    ];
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
            var withChecks = SnippetLoopChecks.Add(compilation, tree, ct);
            using (timing?.Measure($"emit_{++attempt}"))
                output = Emit(withChecks ?? compilation, ct);
            if (withChecks != null && output.Diagnostics.Any(static d => d.Severity >= DiagnosticSeverity.Warning))
            {
                // Report positions in the user's source, unless the added checks themselves failed.
                var original = Emit(compilation, ct);
                if (original.AssemblyBytes != null && output.AssemblyBytes == null)
                    return output with { Errors = FormatDiagnostics(output.Diagnostics, DiagnosticSeverity.Error) };
                output = original.AssemblyBytes == null ? original : output with { Diagnostics = original.Diagnostics };
            }
            if (output.AssemblyBytes is not null)
                return CallsAssetDatabaseRefresh(compilation, tree, ct)
                    ? new([], null, null, "Snippets should not call `AssetDatabase.Refresh`. Use `refresh_asset_database` instead.")
                    : output;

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

    static bool CallsAssetDatabaseRefresh(CSharpCompilation compilation, SyntaxTree tree, CancellationToken ct)
    {
        var source = tree.GetText(ct).ToString();
        if (!source.Contains("Refresh", StringComparison.Ordinal) && !source.Contains('\\'))
            return false;

        var model = compilation.GetSemanticModel(tree);
        foreach (var identifier in tree.GetRoot(ct).DescendantNodes().OfType<IdentifierNameSyntax>())
            if (identifier.Identifier.ValueText == "Refresh"
                && model.GetSymbolInfo(identifier, ct).Symbol is IMethodSymbol method
                && method.ContainingType.ToDisplayString() == "UnityEditor.AssetDatabase")
                return true;

        return false;
    }

    internal static Output Emit(
        string assemblyNamePrefix,
        string source,
        string sourceFileName,
        IEnumerable<MetadataReference> references,
        OptimizationLevel optimizationLevel,
        SyntaxTree? attributes = null)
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
        if (attributes != null)
            compilation = compilation.AddSyntaxTrees(attributes);
        return Emit(compilation, default);
    }

    static CSharpCompilation CreateCompilation(
        string assemblyNamePrefix,
        SyntaxTree syntaxTree,
        IEnumerable<MetadataReference> references,
        CSharpCompilationOptions options)
    {
        var compilation = CSharpCompilation.Create(
            assemblyNamePrefix + Guid.NewGuid().ToString("N"),
            [syntaxTree],
            references,
            options
        );
        return compilation.AddSyntaxTrees(
            polyfills
                .Where(polyfill => compilation.GetTypeByMetadataName(polyfill.TypeName) is not { DeclaredAccessibility: Accessibility.Public })
                .Select(static polyfill => polyfill.Tree)
        );
    }

    /// <summary>
    /// Declares that the compiled assembly can access private members of all given assemblies. .NET requires this.
    /// Mono ignores it, and Unity grants the access after it has loaded the assembly.
    /// </summary>
    internal static SyntaxTree CreatePrivateAccessAttributes(IEnumerable<string> assemblyNames)
    {
        const string typeName = "IgnoresAccessChecksToAttribute";
        var attributes = assemblyNames.Select(static name =>
            $"[assembly: System.Runtime.CompilerServices.{typeName}({SymbolDisplay.FormatLiteral(name, quote: true)})]");
        return CSharpSyntaxTree.ParseText(
            $$"""
              #pragma warning disable // the project and the Unity package can have the same attribute
              {{string.Join('\n', attributes)}}
              namespace System.Runtime.CompilerServices
              {
                  [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
                  sealed class {{typeName}}(string assemblyName) : Attribute;
              }
              """,
            parseOptions,
            typeName + ".cs",
            Encoding.UTF8
        );
    }

    static (string, SyntaxTree) CreatePolyfill(string namespaceName, string typeName, string members = "")
        => (
            $"{namespaceName}.{typeName}",
            CSharpSyntaxTree.ParseText(
                $"namespace {namespaceName} {{ internal sealed class {typeName} : System.Attribute {{ {members} }} }}",
                parseOptions,
                typeName + ".cs",
                Encoding.UTF8
            )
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
            emit.Success ? [.. emit.Diagnostics, .. FindTemporaryUnityTypes(compilation, ct)] : emit.Diagnostics,
            emit.Success ? assembly.ToArray() : null,
            emit.Success ? pdb.ToArray() : null
        );
    }

    static IEnumerable<Diagnostic> FindTemporaryUnityTypes(CSharpCompilation compilation, CancellationToken ct)
    {
        var tree = compilation.SyntaxTrees[0];
        var derivedClasses = tree.GetRoot(ct)
            .DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
            .OfType<ClassDeclarationSyntax>()
            .Where(static declaration => declaration.BaseList is not null);

        foreach (var declaration in derivedClasses)
        {
            var type = compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration, ct)!;
            if (IsUnityObject(type))
                yield return Diagnostic.Create(
                    "CONDUIT001",
                    "Conduit",
                    $"`{type.Name}` derives from `{type.BaseType!.Name}`. Unity unloads snippet types at the next script reload, "
                    + "so remaining instances become missing scripts. Put the type in a project script to keep it.",
                    DiagnosticSeverity.Warning,
                    DiagnosticSeverity.Warning,
                    isEnabledByDefault: true,
                    warningLevel: 1,
                    location: declaration.Identifier.GetLocation()
                );
        }

        static bool IsUnityObject(INamedTypeSymbol? type)
            => type is not null && (type.ToDisplayString() == "UnityEngine.Object" || IsUnityObject(type.BaseType));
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
