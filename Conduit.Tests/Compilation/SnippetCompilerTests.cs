using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Conduit;

public sealed class SnippetCompilerTests
{
    static readonly MetadataReference[] platformReferences =
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
         ?? throw new InvalidOperationException("Trusted platform assemblies were not provided."))
        .Split(Path.PathSeparator)
        .Select(static path => MetadataReference.CreateFromFile(path))
        .ToArray();

    [Test]
    public async Task AccessiblePlayerReferenceUsesItsExactPath()
    {
        var path = typeof(SnippetCompilerTests).Assembly.Location;
        var reference = new BridgeAssemblyReference
        {
            Id = "the runtime identity is only needed when transferring the file",
            Path = path,
            Length = new FileInfo(path).Length,
        };

        await Assert.That(SnippetCompiler.TryResolveAccessiblePath(reference))
            .IsEqualTo(path);
    }

    [Test]
    public async Task AccessiblePlayerReferenceRejectsDifferentFileLength()
    {
        var path = typeof(SnippetCompilerTests).Assembly.Location;
        var reference = new BridgeAssemblyReference
        {
            Path = path,
            Length = new FileInfo(path).Length + 1,
        };

        await Assert.That(SnippetCompiler.TryResolveAccessiblePath(reference)).IsNull();
    }

    [Test]
    public async Task ProtonZDriveReferenceMapsToItsLinuxHostPath()
    {
        if (OperatingSystem.IsWindows())
            return;

        var path = typeof(SnippetCompilerTests).Assembly.Location;
        var reference = new BridgeAssemblyReference
        {
            Path = "Z:" + path.Replace('/', '\\'),
            Length = new FileInfo(path).Length,
        };

        await Assert.That(SnippetCompiler.TryResolveAccessiblePath(reference))
            .IsEqualTo(path);
    }

    [Test]
    [Arguments(false, "Temp/Conduit")]
    [Arguments(true, "Library/Conduit")]
    public async Task EditorArtifactUsesConfiguredProjectRelativeFile(
        bool preserveSnippets,
        string storageDirectory
    )
    {
        var root = Path.Combine(Path.GetTempPath(), $"conduit-artifact-{Guid.NewGuid():N}");
        var bytes = "compiled"u8.ToArray();
        try
        {
            var artifact = await SnippetCompiler.CreateArtifactAsync(
                root,
                "1.dll",
                "application/vnd.microsoft.portable-executable",
                preserveSnippets,
                bytes,
                CancellationToken.None
            );

            await Assert.That(artifact.RelativePath?.Replace('\\', '/'))
                .IsEqualTo($"{storageDirectory}/1.dll");
            await Assert.That(artifact.Length).IsEqualTo(bytes.LongLength);
            await Assert.That(File.ReadAllBytes(Path.Combine(root, storageDirectory, "1.dll")))
                .IsEquivalentTo(bytes);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ParserSeparatesImportsDeclarationsFieldsAndBody()
    {
        var parsed = ConduitCodeParser.Parse(
            "using System;\n"
            + "sealed class Helper { }\n"
            + "static int count;\n"
            + "count++; return count;"
        );

        await Assert.That(parsed.Usings).Count().IsEqualTo(1);
        await Assert.That(parsed.TypeDeclarations).Count().IsEqualTo(1);
        await Assert.That(parsed.StaticFields).Count().IsEqualTo(1);
        await Assert.That(parsed.Body.Text).Contains("count++; return count;");
    }

    [Test]
    public async Task ParserRejectsNamespaceAndPreprocessorDirectives()
    {
        await Assert.That(() => ConduitCodeParser.Parse("namespace Invalid { }"))
            .Throws<SnippetParseException>();
        await Assert.That(() => ConduitCodeParser.Parse("#define INVALID"))
            .Throws<SnippetParseException>();
    }

    [Test]
    public async Task ParserAcceptsSearchHelperInsideInterpolation()
    {
        var parsed = ConduitCodeParser.Parse(
            "return $\"{SearchMany<GameObject>(\"ConduitDirtySave\").Length}\";"
        );

        await Assert.That(parsed.Body.Text)
            .IsEqualTo("return $\"{SearchMany<GameObject>(\"ConduitDirtySave\").Length}\";");
    }

    [Test]
    [Arguments("using Probe.Resource<int> resource = new();", 1)]
    [Arguments("_ = 0;\nusing Probe.Resource<int> resource = new();", 1)]
    [Arguments("using global::" + SnippetSourceBuilder.Namespace + ".Probe.Resource<int> resource = new();", 1)]
    [Arguments("using Probe.Resource<System.Collections.Generic.List<(int X, string Y)>> resource = new();", 1)]
    [Arguments("using Probe.Resource<int>? resource = new Probe.Resource<int>();", 1)]
    [Arguments("using IDisposable resource = new Probe.Resource<int>();", 1)]
    [Arguments("using ResourceAlias resource = new();", 1)]
    [Arguments("using Probe /* ; } */ .Resource<int>\n    /* name */ @using = new();", 1)]
    [Arguments("using Probe.Resource<int> \\u0072esource = new();", 1)]
    [Arguments("using Probe.Resource<int> resource = new($\"{nameof(Probe)}: {\"; //\"}\");", 1)]
    [Arguments("using Probe.Resource<int> first = new(), second = new();", 2)]
    [Arguments("using var resource = new Probe.Resource<int>();", 1)]
    public async Task UsingDeclarationsCompileAndDisposeAtMethodExit(string statement, int expectedDisposals)
    {
        var declarations = "using System;\n"
            + $"using ResourceAlias = {SnippetSourceBuilder.Namespace}.Probe.Resource<int>;\n"
            + "public static class Probe\n"
            + "{\n"
            + "    public static int Disposed;\n"
            + "    public struct Resource<T> : IDisposable\n"
            + "    {\n"
            + "        public Resource(string text) { }\n"
            + "        public void Dispose() => Disposed++;\n"
            + "    }\n"
            + "}";
        var parsed = ConduitCodeParser.Parse(declarations + "\n" + statement + "\n"
            + "if (Probe.Disposed != 0) throw new InvalidOperationException(\"Disposed before method exit.\");\n"
            + "return new Func<int>(() => Probe.Disposed);");

        var output = CompileUsingSnippet(parsed);
        var errors = output.Diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(errors).IsEmpty();
        await Assert.That(output.AssemblyBytes).IsNotNull();

        var execute = System.Reflection.Assembly.Load(output.AssemblyBytes!)
            .GetType(SnippetSourceBuilder.Namespace + ".TestHost")!
            .GetMethod("Execute")!;
        var getDisposed = (Func<int>)execute.Invoke(null, [CancellationToken.None])!;
        await Assert.That(getDisposed()).IsEqualTo(expectedDisposals);
    }

    [Test]
    [Arguments("", "using System.IO.MemoryStream stream = new(); return stream.CanRead ? 1 : 0;")]
    [Arguments("using System;", "return Math.Abs(-1);")]
    [Arguments("using global::System.IO;", "using MemoryStream stream = new(); return stream.CanRead ? 1 : 0;")]
    [Arguments("using Stream = System.IO.MemoryStream;", "using Stream stream = new(); return stream.CanRead ? 1 : 0;")]
    [Arguments("using @static = System.IO.MemoryStream;", "using @static stream = new(); return stream.CanRead ? 1 : 0;")]
    [Arguments("using static System.Math;", "return Abs(-1);")]
    [Arguments("using static System.Collections.Generic.Comparer<int>;", "return Default.Compare(2, 1);")]
    [Arguments("using Pair = (int X, int Y);", "Pair pair = (1, 2); return pair.X;")]
    [Arguments("using unsafe Pointer = int*;", "unsafe { Pointer value = null; return value == null ? 1 : 0; }")]
    [Arguments("using System.IO;", "using (var stream = new MemoryStream()) { return stream.CanRead ? 1 : 0; }")]
    public async Task UsingDirectivesAndResourceStatementsCompileInTheirOwnScopes(string directive, string body)
    {
        var parsed = ConduitCodeParser.Parse(directive + "\n" + body);
        var output = CompileUsingSnippet(parsed);
        var errors = output.Diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(errors).IsEmpty();
        await Assert.That(output.AssemblyBytes).IsNotNull();

        var execute = System.Reflection.Assembly.Load(output.AssemblyBytes!)
            .GetType(SnippetSourceBuilder.Namespace + ".TestHost")!
            .GetMethod("Execute")!;
        await Assert.That(execute.Invoke(null, [CancellationToken.None])).IsEqualTo(1);
    }

    [Test]
    public async Task UsingDeclarationDiagnosticsKeepSnippetCoordinates()
    {
        var declarations = "using System.IO;\n"
            + "class Helper { }\n"
            + "static int count;";
        var body = "\nusing /* resource */ MemoryStream\n"
            + "    stream = new();\n"
            + "return missing;";
        var source = declarations + body;
        var parsed = ConduitCodeParser.Parse(source);
        await Assert.That(parsed.Body.Text).IsEqualTo(body);

        var sourceFileName = nameof(UsingDeclarationDiagnosticsKeepSnippetCoordinates) + ".cs";
        var output = CompileUsingSnippet(parsed, sourceFileName);
        var errors = output.Diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(output.AssemblyBytes).IsNull();
        await Assert.That(errors).Count().IsEqualTo(1);
        await Assert.That(errors[0].Id).IsEqualTo("CS0103");

        var expectedPosition = Microsoft.CodeAnalysis.Text.SourceText
            .From(source)
            .Lines.GetLinePosition(source.IndexOf("missing", StringComparison.Ordinal));
        var location = errors[0].Location.GetMappedLineSpan();
        await Assert.That(location.Path).IsEqualTo(sourceFileName);
        await Assert.That(location.StartLinePosition).IsEqualTo(expectedPosition);
    }

    [Test]
    [Arguments("using System.Text;")]
    [Arguments("class Late { }")]
    [Arguments("static int late;")]
    [Arguments("namespace N { }")]
    [Arguments("global using System;")]
    [Arguments("extern alias Other;")]
    [Arguments("#define FLAG")]
    public async Task UsingDeclarationsDoNotRelaxSnippetOrderingOrUnsupportedForms(string item)
    {
        await Assert.That(() => ConduitCodeParser.Parse(
                "using System.IO.MemoryStream stream = new();\n" + item
            ))
            .Throws<SnippetParseException>();
    }

    [Test]
    public async Task PlayerDetourSourceFilenameCanBeReusedFromMemory()
    {
        var scripts = new SnippetCompiler.ScriptCache();
        var first = await SnippetCompiler.PrepareDetourArtifactAsync(
            "player:12345",
            "return 7;",
            false,
            scripts,
            CancellationToken.None
        );
        var second = await SnippetCompiler.PrepareDetourArtifactAsync(
            "player:12345",
            first.Artifact!.Value.FileName,
            false,
            scripts,
            CancellationToken.None
        );

        await Assert.That(second.Failure).IsNull();
        await Assert.That(second.Artifact).IsEqualTo(first.Artifact);

        var afterReload = await SnippetCompiler.PrepareDetourArtifactAsync(
            "player:12345",
            first.Artifact.Value.FileName,
            false,
            new(),
            CancellationToken.None
        );
        await Assert.That(afterReload.Failure?.Outcome).IsEqualTo(ToolOutcome.CompileError);
    }

    [Test]
    public async Task EditorDetourSourceFilenameReloadsChangedFile()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"conduit-script-cache-{Guid.NewGuid():N}"
        );
        var scripts = new SnippetCompiler.ScriptCache();
        try
        {
            var first = await SnippetCompiler.PrepareDetourArtifactAsync(
                target: root,
                source: "return 1;",
                preserveSnippets: false,
                scripts: scripts,
                ct: CancellationToken.None
            );
            var firstArtifact = first.Artifact!.Value;
            var path = Path.Combine(root, "Temp", "Conduit", firstArtifact.FileName);
            var writeTime = File.GetLastWriteTimeUtc(path);

            // preserve size and timestamp to prove the source text invalidates the cache.
            await File.WriteAllTextAsync(path, "return 2;");
            File.SetLastWriteTimeUtc(path, writeTime);

            var changed = await SnippetCompiler.PrepareDetourArtifactAsync(
                target: root,
                source: firstArtifact.FileName,
                preserveSnippets: false,
                scripts: scripts,
                ct: CancellationToken.None
            );
            var unchanged = await SnippetCompiler.PrepareDetourArtifactAsync(
                target: root,
                source: firstArtifact.FileName,
                preserveSnippets: false,
                scripts: scripts,
                ct: CancellationToken.None
            );

            await Assert.That(changed.Artifact?.Source).IsEqualTo("return 2;");
            await Assert.That(changed.Artifact?.Id).IsNotEqualTo(firstArtifact.Id);
            await Assert.That(unchanged.Artifact).IsEqualTo(changed.Artifact);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task TwoServersNeverUseTheSameSnippetName()
    {
        var root = Path.Combine(Path.GetTempPath(), $"conduit-snippet-names-{Guid.NewGuid():N}");
        try
        {
            var servers = Enumerable.Range(0, 4).Select(server => Task.Run(async () =>
            {
                var scripts = new SnippetCompiler.ScriptCache();
                var artifacts = new List<SourceArtifact>();
                for (var index = 0; index < 50; index++)
                {
                    var result = await SnippetCompiler.PrepareDetourArtifactAsync(
                        root, $"return {server * 1000 + index};", preserveSnippets: false, scripts, CancellationToken.None);
                    artifacts.Add(result.Artifact!.Value);
                }
                return artifacts;
            }));

            foreach (var artifact in (await Task.WhenAll(servers)).SelectMany(artifacts => artifacts))
                await Assert.That(await File.ReadAllTextAsync(Path.Combine(root, "Temp", "Conduit", artifact.FileName))).IsEqualTo(artifact.Source);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("var s = \"\"\"a \" b\"\"\"; return s;", "a \" b")]
    [Arguments("return $$\"\"\"\na \" {{2}}\n\"\"\";", "a \" 2")]
    [Arguments("static (int a, int b) pair = (1, 2); return pair.a;", 1)]
    [Arguments("static unsafe delegate*<void> callback; return 42;", 42)]
    [Arguments("var q = new ConcurrentQueue<int>(); q.Enqueue(1); return q.Count;", 1)]
    [Arguments("return new ConcurrentDictionary<int, string>().Count;", 0)]
    public async Task ValidSnippetsSurviveWrapping(string source, object expected)
    {
        var execute = await CompileEntryPoint(source);
        await Assert.That(execute.Invoke(null, [CancellationToken.None])).IsEqualTo(expected);
    }

    [Test]
    [Arguments("UnityEditor.AssetDatabase.Refresh();")]
    [Arguments("using UnityEditor; AssetDatabase /* comment */ . Refresh (1);")]
    [Arguments("using static UnityEditor.AssetDatabase; Refresh();")]
    [Arguments("using DB = UnityEditor.AssetDatabase; DB.Refresh();")]
    public async Task RefuseCallsBoundToUnityRefresh(string source)
    {
        var output = CompileWithLibrary(
            source,
            "namespace UnityEditor { public static class AssetDatabase { public static void Refresh(int i = 0) {} } }"
        );

        await Assert.That(output.AssemblyBytes).IsNull();
        await Assert.That(output.Errors).Contains("refresh_asset_database");
    }

    [Test]
    [Arguments("class Probe : UnityEngine.MonoBehaviour { } return 1;", true)]
    [Arguments("static class Outer { class Probe : UnityEngine.MonoBehaviour { } } return 1;", true)]
    [Arguments("class Probe : System.Exception { } return 1;", false)]
    public async Task WarnAboutSnippetTypesThatUnityWouldLose(string source, bool warns)
    {
        var output = CompileWithLibrary(
            source,
            "namespace UnityEngine { public class Object { } public class MonoBehaviour : Object { } }"
        );

        await Assert.That(output.AssemblyBytes).IsNotNull();
        await Assert.That(output.Diagnostics.Any(static value => value.GetMessage().Contains("missing scripts"))).IsEqualTo(warns);
    }

    [Test]
    [Arguments("// Avoid AssetDatabase.Refresh()\nreturn 1;")]
    [Arguments("return \"AssetDatabase.Refresh()\";")]
    [Arguments("return $\"\"\"AssetDatabase.Refresh() {1}\"\"\";")]
    [Arguments("class AssetDatabase { public static void Refresh() {} } AssetDatabase.Refresh();")]
    public async Task AllowRefreshTextAndUnrelatedMethods(string source)
        => await CompileEntryPoint(source);

    [Test]
    public async Task UserAliasOverridesTheDefault()
    {
        var output = SnippetCompilationEngine.Compile(
            "TestHost",
            "test.cs",
            ConduitCodeParser.Parse("using Object = System.Object; return typeof(Object).FullName;"),
            platformReferences,
            ["using Object = UnityEngine.Object;"],
            []
        );
        await Assert.That(LoadEntryPoint(output).Invoke(null, [CancellationToken.None])).IsEqualTo("System.Object");
    }

    [Test]
    public async Task BlockCommentAtEndRequiresAClosingDelimiter()
    {
        var execute = await CompileEntryPoint("return 1; /* closed */");
        await Assert.That(execute.Invoke(null, [CancellationToken.None])).IsEqualTo(1);
        var error = await Assert.That(() => ConduitCodeParser.Parse("return 1;\n/* open")).Throws<SnippetParseException>();
        await Assert.That(error!.Message).Contains("block comment");
    }

    [Test]
    public async Task ExecuteCodeCompilationSuppressesNullableWarnings()
    {
        var parsed = ConduitCodeParser.Parse(
            "string? value = null;\n"
            + "return value.Length;"
        );
        var output = SnippetCompilationEngine.Compile(
            "TestHost",
            "test.cs",
            parsed,
            platformReferences,
            ["using System;"],
            []
        );
        var warnings = output.Diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning)
            .ToArray();

        await Assert.That(output.AssemblyBytes).IsNotNull();
        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    [Arguments("int Broken() { return; }")]
    [Arguments("Func<int> broken = () => { return; };")]
    [Arguments("Func<int> broken = delegate { return; };")]
    public async Task MixedReturnsDoNotMaskNestedErrors(string nested)
    {
        var source = nested + "\nif (ct.IsCancellationRequested) return;\nreturn 1;";
        var output = CompileSnippet(source);
        var error = output.Diagnostics.Single(static d => d.Severity == DiagnosticSeverity.Error);
        await Assert.That(error.Id).IsEqualTo("CS0126");
        await Assert.That(error.Location.GetMappedLineSpan().StartLinePosition.Line).IsEqualTo(0);
    }

    [Test]
    [Arguments("async Task F() { await Task.Yield(); return; } F().Wait();")]
    [Arguments("Func<Task> f = async () => { await Task.Yield(); return; }; f().Wait();")]
    [Arguments("Func<Task> f = async delegate { await Task.Yield(); }; f().Wait();")]
    [Arguments("var await = 7; if (await != 7) throw new Exception();")]
    [Arguments("int await(int x) => x; if (await(7) != 7) throw new Exception();")]
    [Arguments("_ = \"await Task.Yield(); return;\"; /* await Task.Yield(); */")]
    public async Task NestedAwaitAndIdentifiersRunSynchronously(string setup)
    {
        var execute = await CompileEntryPoint(setup + "\nvar n = 1; ref int r = ref n; r++; return n;");
        await Assert.That(execute.Invoke(null, [CancellationToken.None])).IsEqualTo(2);
    }

    [Test]
    [Arguments("await Task.Yield();")]
    [Arguments("var pending = Task.Yield(); await pending;")]
    [Arguments("await (Task.Yield());")]
    [Arguments("await using var stream = new System.IO.MemoryStream();")]
    [Arguments("await using (new System.IO.MemoryStream()) { }")]
    [Arguments("async System.Collections.Generic.IAsyncEnumerable<int> Read() { yield return 1; }"
               + " await foreach (var item in Read()) { if (item != 1) throw new Exception(); }")]
    public async Task EntryPointAwaitSupportsMixedReturnsAndInferredNamespaces(string setup)
    {
        var execute = await CompileEntryPoint(
            setup + "\nif (ct.IsCancellationRequested) return /* no result */;\nreturn BindingFlags.Public;"
        );
        var canceled = (Task<object>)execute.Invoke(null, [new CancellationToken(true)])!;
        var completed = (Task<object>)execute.Invoke(null, [CancellationToken.None])!;
        await Assert.That(await canceled).IsNull();
        await Assert.That(await completed).IsEqualTo(BindingFlags.Public);
    }

    [Test]
    [Arguments("return;", typeof(void))]
    [Arguments("await Task.Yield(); return;", typeof(Task))]
    public async Task BareReturnsExecuteWithoutResults(string source, Type returnType)
    {
        var execute = await CompileEntryPoint(source);
        await Assert.That(execute.ReturnType).IsEqualTo(returnType);
        if (execute.Invoke(null, [CancellationToken.None]) is Task task)
            await task;
    }

    [Test]
    public async Task AsyncRetryPreservesWarningsAndDebugLocations()
    {
        var output = CompileSnippet(
            "class Helper { }\n"
            + "await Task.Yield();\n"
            + "int unused = 42;\n"
            + "if (ct.IsCancellationRequested) return;\n"
            + "if (BindingFlags.Public != 0) throw new InvalidOperationException();\n"
            + "return 1;"
        );
        var warning = output.Diagnostics.Single(static d => d.Severity == DiagnosticSeverity.Warning);
        await Assert.That(warning.Location.GetMappedLineSpan().StartLinePosition.Line).IsEqualTo(2);
        var execute = LoadEntryPoint(output);
        var task = (Task<object>)execute.Invoke(null, [CancellationToken.None])!;
        var exception = await Assert.That(async () => await task).Throws<InvalidOperationException>();
        var frame = new System.Diagnostics.StackTrace(exception!, true).GetFrame(0)!;
        await Assert.That(frame.GetFileName()).IsEqualTo("test.cs");
        await Assert.That(frame.GetFileLineNumber()).IsEqualTo(5);
    }

    [Test]
    [Arguments("while (true) ;")]
    [Arguments("do Console.Out.Flush(); while (true);")]
    [Arguments("for (;;) { }")]
    [Arguments("while (true) try { throw new Exception(); } catch { }")]
    [Arguments("spin: goto spin;")]
    [Arguments("switch (Environment.ProcessId) { case 0: goto default; default: goto case 0; }")]
    [Arguments("foreach (var _ in Endless()) { }\nstatic System.Collections.Generic.IEnumerable<int> Endless() { while (true) yield return 1; }")]
    public async Task UnityCanStopEndlessLoops(string source)
    {
        var execute = CompileWithLoopChecks(source);
        var run = Task.Run(() => execute.Invoke(null, [CancellationToken.None]));
        var exception = await Assert.That(async () => await run.WaitAsync(TimeSpan.FromSeconds(30))).Throws<TargetInvocationException>();
        await Assert.That(exception!.InnerException).IsTypeOf<OperationCanceledException>();
        await Assert.That(exception.InnerException!.StackTrace!).Contains("test.cs:line 2");
    }

    [Test]
    [Arguments("foreach (var p in new[] { 1, 2 }) var text = p.ToString();")]
    [Arguments("while (true) label: goto label;")]
    public async Task LoopChecksDoNotMakeInvalidLoopBodiesLegal(string source)
    {
        const string library = "namespace Conduit { public static class SnippetLoop { public static void Check() { } } }";
        var output = CompileWithLibrary(source, library);
        await Assert.That(output.AssemblyBytes).IsNull();
        await Assert.That(output.Errors).Contains("CS1023");
    }

    [Test]
    public async Task MissingLoopCheckReportsTheCompilerError()
    {
        var output = CompileWithLibrary("while (true) { }", "namespace Conduit { public static class SnippetLoop { } }");
        await Assert.That(output.AssemblyBytes).IsNull();
        await Assert.That(output.Errors).Contains("Check");
    }

    static MethodInfo CompileWithLoopChecks(string source)
    {
        const string library = """
            namespace Conduit
            {
                public static class SnippetLoop
                {
                    static int calls;
                    public static void Check() { if (++calls == 1000) throw new System.OperationCanceledException(); }
                }
            }
            """;
        var output = CompileWithLibrary("using System;\n" + source, library);
        // the snippet finds the library because both are in the same context
        var context = new System.Runtime.Loader.AssemblyLoadContext(nameof(UnityCanStopEndlessLoops));
        context.LoadFromStream(new MemoryStream(EmitLibrary(library)));
        return context.LoadFromStream(new MemoryStream(output.AssemblyBytes!), new MemoryStream(output.PdbBytes!))
            .GetType(SnippetSourceBuilder.Namespace + ".TestHost")!
            .GetMethod("Execute")!;
    }

    static async Task<MethodInfo> CompileEntryPoint(string source)
    {
        var output = CompileSnippet(source);
        await Assert.That(output.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        return LoadEntryPoint(output);
    }

    static MethodInfo LoadEntryPoint(SnippetCompilationEngine.Output output) =>
        System.Reflection.Assembly.Load(output.AssemblyBytes!, output.PdbBytes!)
            .GetType(SnippetSourceBuilder.Namespace + ".TestHost")!
            .GetMethod("Execute")!;

    static SnippetCompilationEngine.Output CompileUsingSnippet(SnippetParseResult parsed, string sourceFileName = "test.cs") =>
        SnippetCompilationEngine.Compile("TestHost", sourceFileName, parsed, platformReferences, [], []);

    static SnippetCompilationEngine.Output CompileWithLibrary(string source, string librarySource)
    {
        return SnippetCompilationEngine.Compile(
            "TestHost",
            "test.cs",
            ConduitCodeParser.Parse(source),
            [.. platformReferences, MetadataReference.CreateFromImage(EmitLibrary(librarySource))],
            [],
            []
        );
    }

    static byte[] EmitLibrary(string source)
    {
        using var image = new MemoryStream();
        CSharpCompilation.Create(
                "Library",
                [CSharpSyntaxTree.ParseText(source)],
                platformReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            )
            .Emit(image);
        return image.ToArray();
    }

    static SnippetCompilationEngine.Output CompileSnippet(string source) =>
        SnippetCompilationEngine.Compile(
            "TestHost",
            "test.cs",
            ConduitCodeParser.Parse(source),
            platformReferences,
            ["using System;", "using System.Threading.Tasks;"],
            []
        );
}
