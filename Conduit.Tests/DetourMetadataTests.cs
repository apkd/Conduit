using System.Reflection;
using System.Reflection.Metadata;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Conduit;

public sealed class DetourMetadataTests
{
    [Test]
    public async Task CatalogReadsOnlyChangedAssembliesAgain()
    {
        var directory = Directory.CreateTempSubdirectory("conduit-method-catalog-");
        try
        {
            var path = Path.Combine(directory.FullName, "fixture.dll");
            await Assert.That(Resolve("CatalogOwner.First")).IsNull();

            Emit("public static class CatalogOwner { public static int First() => 1; }");
            var first = Resolve("CatalogOwner.First");
            await Assert.That(first).IsNotNull();
            await Assert.That(Resolve("CatalogOwner.First")).IsSameReferenceAs(first);

            Emit("public static class CatalogOwner { public static int First() => 1; public static int Second() => 2; }");
            await Assert.That(Resolve("CatalogOwner.Second")).IsNotNull();

            MethodTarget? Resolve(string selector) => MethodCatalog.Create([path]).Resolve(selector).Target;

            void Emit(string source)
            {
                using var output = File.Create(path);
                var emitted = CSharpCompilation.Create(
                    "MethodCatalogFixture",
                    [CSharpSyntaxTree.ParseText(source)],
                    [CompilationMetadata.CreateReference(typeof(object).Assembly.Location)],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                ).Emit(output);
                if (!emitted.Success)
                    throw new InvalidOperationException(string.Join("\n", emitted.Diagnostics));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task CatalogDescribesRequiredAbiShapes()
    {
        var catalog = MethodCatalog.Create([typeof(DetourMetadataTests).Assembly.Location]);

        var refReadonly = catalog.Resolve("DetourSignatureFixture.RefReadonly").Target;
        await Assert.That(refReadonly).IsNotNull();
        await Assert.That(refReadonly!.ReplacementDeclaration).Contains("ref readonly int Replace(int arg0)");

        var span = catalog.Resolve("DetourSignatureFixture.EchoSpan").Target;
        await Assert.That(span).IsNotNull();
        await Assert.That(span!.ReplacementDeclaration).Contains(
            "global::System.Span<int> Replace(global::System.Span<int> arg0)"
        );

        var pointer = catalog.Resolve("DetourSignatureFixture.EchoPointer").Target;
        await Assert.That(pointer).IsNotNull();
        await Assert.That(pointer!.ReplacementDeclaration).Contains("int* Replace(int* arg0)");

        var functionPointer = catalog.Resolve("DetourSignatureFixture.EchoFunctionPointer").Target;
        await Assert.That(functionPointer).IsNotNull();
        await Assert.That(functionPointer!.ReplacementDeclaration).Contains("delegate* unmanaged[Cdecl]<int, int>");

        var modifiers = catalog.Resolve("DetourSignatureFixture.EchoFunctionPointerModifiers").Target;
        await Assert.That(modifiers).IsNotNull();
        await Assert.That(modifiers!.ReplacementDeclaration).Contains(
            "delegate*<ref int, in int, out int, ref readonly int, ref readonly int> Replace("
            + "delegate*<ref int, in int, out int, ref readonly int, ref readonly int> arg0)"
        );

        var conventions = catalog.Resolve("DetourSignatureFixture.EchoFunctionPointerConventions").Target;
        await Assert.That(conventions).IsNotNull();
        await Assert.That(conventions!.ReplacementDeclaration)
            .Contains("Replace(delegate* unmanaged[Stdcall, SuppressGCTransition]<int, int> arg0)");
    }

    [Test]
    public async Task ReflectedNullableCallbackSelectsOnlyTheNullableOverload()
    {
        var catalog = MethodCatalog.Create([typeof(DetourMetadataTests).Assembly.Location]);
        const string method = "Conduit.DetourMetadataTests.DetourSignatureFixture::OptionalCallbacks";
        const string type = "System.ValueTuple<int, delegate* unmanaged[Stdcall]<int, void>[]>";
        var canonical = catalog.Resolve($"{method}(System.Nullable<{type}>) -> void").Target;
        await Assert.That(canonical).IsNotNull();
        await Assert.That(catalog.Resolve($"{method}({type}?) -> void").Target).IsSameReferenceAs(canonical);
        await Assert.That(catalog.Resolve($"{method}({type}) -> void").Target).IsNull();
    }

    [Test]
    public async Task CatalogEscapesKeywordTypeAndMethodIdentifiers()
    {
        var catalog = MethodCatalog.Create([typeof(DetourMetadataTests).Assembly.Location]);

        var method = catalog.Resolve("DetourSignatureFixture.@event").Target;

        await Assert.That(method).IsNotNull();
        await Assert.That(method!.ReplacementDeclaration).Contains(
            "global::Conduit.DetourMetadataTests.@class Replace("
            + "global::Conduit.DetourMetadataTests.@class arg0)"
        );
    }

    [Test]
    public async Task CatalogRejectsConstructorsAndGenericDeclarations()
    {
        var catalog = MethodCatalog.Create([typeof(DetourMetadataTests).Assembly.Location]);

        var constructor = catalog.Resolve("DetourSignatureFixture..ctor");
        await Assert.That(constructor.Target).IsNull();
        await Assert.That(constructor.Diagnostic).Contains("constructors are not supported");

        var generic = catalog.Resolve("GenericDetourFixture.Echo");
        await Assert.That(generic.Target).IsNull();
        await Assert.That(generic.Diagnostic).Contains("generic methods and methods declared on generic types are not supported");
    }

    [Test]
    public async Task CatalogDescribesParameterModifiersAndCanonicalOverloads()
    {
        var catalog = MethodCatalog.Create([typeof(DetourMetadataTests).Assembly.Location]);

        var modifiers = catalog.Resolve("DetourSignatureFixture.RefParameters").Target;
        await Assert.That(modifiers).IsNotNull();
        await Assert.That(catalog.Resolve(modifiers!.CanonicalSelector).Target).IsSameReferenceAs(modifiers);
        await Assert.That(catalog.Resolve(modifiers.CanonicalSelector.Replace(", ", ",").Replace(" -> ", "->")).Target)
            .IsSameReferenceAs(modifiers);
        await Assert.That(modifiers!.ReplacementDeclaration)
            .Contains("void Replace(ref int arg0, in int arg1, out int arg2)");

        var refReadonly = catalog.Resolve("DetourSignatureFixture.RefReadonlyParameter").Target;
        await Assert.That(refReadonly).IsNotNull();
        await Assert.That(refReadonly!.ReplacementDeclaration)
            .Contains("void Replace(ref readonly int arg0)");

        var ambiguous = catalog.Resolve("DetourSignatureFixture.Overload");
        await Assert.That(ambiguous.Target).IsNull();
        await Assert.That(ambiguous.Outcome).IsEqualTo(ToolOutcome.AmbiguousTarget);
        await Assert.That(ambiguous.Diagnostic).Contains("(int) -> int");
        await Assert.That(ambiguous.Diagnostic).Contains("(string) -> string");

        var canonical = ambiguous.Diagnostic!
            .Split('\n')
            .Single(static line => line.EndsWith("(int) -> int", StringComparison.Ordinal));
        var canonicalTarget = catalog.Resolve(canonical).Target;
        await Assert.That(canonicalTarget).IsNotNull();
        var type = typeof(DetourSignatureFixture);
        var memberSelector = "::Overload(int) -> int";
        await Assert.That(catalog.Resolve(type.FullName!.Replace('+', '.') + memberSelector).Target)
            .IsSameReferenceAs(canonicalTarget);
        await Assert.That(catalog.Resolve($"{type.FullName}, {type.Assembly.GetName().Name}{memberSelector}").Target)
            .IsSameReferenceAs(canonicalTarget);
        await Assert.That(catalog.Resolve($"{type.FullName}, MissingAssembly{memberSelector}").Target).IsNull();

        var clrStyle = canonical.Replace(
            "(int) -> int",
            "(global::System.Int32) -> System.Int32",
            StringComparison.Ordinal
        );
        await Assert.That(catalog.Resolve(clrStyle).Target).IsSameReferenceAs(canonicalTarget);
        foreach (var selector in new[]
                 {
                     "DetourSignatureFixture.Overload(int)",
                     $"{type.FullName!.Replace('+', '.')}.Overload( int )",
                     $"{type.FullName}::Overload(System.Int32)",
                     canonical.Split(" -> ")[0],
                 })
            await Assert.That(catalog.Resolve(selector).Target).IsSameReferenceAs(canonicalTarget);

        foreach (var signature in new[] { "(bool)", "(int) -> string" })
        {
            var mismatch = catalog.Resolve("DetourSignatureFixture.Overload" + signature);
            await Assert.That(mismatch.Target).IsNull();
            await Assert.That(mismatch.Diagnostic).Contains("(int) -> int");
            await Assert.That(mismatch.Diagnostic).Contains("(string) -> string");
        }
    }

    [Test]
    public async Task CatalogRejectsAbstractAndNativeMethods()
    {
        var catalog = MethodCatalog.Create([typeof(DetourMetadataTests).Assembly.Location]);

        var abstractMethod = catalog.Resolve("AbstractDetourFixture.Abstract");
        await Assert.That(abstractMethod.Target).IsNull();
        await Assert.That(abstractMethod.Diagnostic).Contains("no managed implementation body");

        var nativeMethod = catalog.Resolve("DetourSignatureFixture.Native");
        await Assert.That(nativeMethod.Target).IsNull();
        await Assert.That(nativeMethod.Diagnostic).Contains("P/Invoke methods are not supported");
    }

    [Test]
    public async Task PublicizerChangesVisibilityWithoutChangingModuleIdentity()
    {
        var path = typeof(DetourMetadataTests).Assembly.Location;
        var reference = MetadataPublicizer.CreateReference(path);
        var metadata = (Microsoft.CodeAnalysis.AssemblyMetadata)reference.GetMetadata();
        var reader = metadata.GetModules()[0].GetMetadataReader();
        var fixture = reader.TypeDefinitions
            .Select(reader.GetTypeDefinition)
            .Single(definition => reader.GetString(definition.Name) == nameof(DetourSignatureFixture));

        await Assert.That(fixture.Attributes & TypeAttributes.VisibilityMask).IsEqualTo(TypeAttributes.NestedPublic);
        foreach (var methodHandle in fixture.GetMethods())
        {
            var method = reader.GetMethodDefinition(methodHandle);
            await Assert.That(method.Attributes & MethodAttributes.MemberAccessMask).IsEqualTo(MethodAttributes.Public);
        }
        foreach (var fieldHandle in fixture.GetFields())
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            await Assert.That(field.Attributes & FieldAttributes.FieldAccessMask).IsEqualTo(FieldAttributes.Public);
        }
        await Assert.That(reader.GetGuid(reader.GetModuleDefinition().Mvid))
            .IsEqualTo(typeof(DetourMetadataTests).Module.ModuleVersionId);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task GeneratedReplacementsSupportRequiredAbiShapes(bool publicizeAll, bool callOriginal)
    {
        var path = typeof(DetourMetadataTests).Assembly.Location;
        var catalog = MethodCatalog.Create([path]);
        var referencePaths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
                          ?? throw new InvalidOperationException("Trusted platform assemblies were not provided."))
            .Split(Path.PathSeparator)
            .Append(path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var session = new DetourSessionCache(
            "test-session",
            referencePaths
                .Select(static path => (MetadataReference)CompilationMetadata.CreateReference(path))
                .ToArray(),
            referencePaths
        );
        var references = publicizeAll
            ? session.GetFullyPublicizedReferences()
            : session.GetCompilationReferences(path);

        // compilation must remain safe after collections move ordinary managed buffers.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        foreach (var methodName in new[]
                 {
                     "RefReadonly",
                     "EchoSpan",
                     "EchoPointer",
                     "EchoFunctionPointer",
                     "EchoFunctionPointerModifiers",
                     "EchoFunctionPointerConventions",
                     "event",
                     "Instance",
                     "RefParameters",
                     "RefReadonlyParameter",
                     "OutParameters",
                 })
        {
            var target = catalog.Resolve("DetourSignatureFixture." + methodName).Target
                         ?? throw new InvalidOperationException(methodName);
            var source = DetourSourceBuilder.BuildSource(
                target,
                "Generated_" + methodName,
                methodName + ".cs",
                ConduitCodeParser.Parse(callOriginal ? OriginalBody(methodName) : DetourSourceBuilder.BuildProbeBody(target)),
                [],
                [],
                async: false
            );
            var compilation = CSharpCompilation.Create(
                "Generated_" + methodName,
                [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), encoding: Encoding.UTF8)],
                references,
                new(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true,
                    nullableContextOptions: NullableContextOptions.Enable
                )
            );
            var diagnostics = compilation.GetDiagnostics()
                .Where(static diagnostic => diagnostic.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
                .ToArray();
            await Assert.That(diagnostics).IsEmpty();

            if (methodName is "RefParameters" or "OutParameters")
            {
                using var assemblyStream = new MemoryStream();
                var emitted = compilation.Emit(assemblyStream);
                await Assert.That(emitted.Success).IsTrue();
                var replacement = System.Reflection.Assembly.Load(assemblyStream.ToArray())
                    .GetType(DetourSourceBuilder.GeneratedNamespace + ".Generated_" + methodName)!
                    .GetMethod("Replace")!;
                if (callOriginal)
                {
                    var original = typeof(DetourSignatureFixture).GetMethod(methodName)!;
                    var field = replacement.DeclaringType!.GetField("__ConduitOriginal")!;
                    field.SetValue(null, original.CreateDelegate(field.FieldType));
                    object?[] expected = [1, 2, null];
                    object?[] actual = [1, 2, null];
                    await Assert.That(replacement.Invoke(null, actual)).IsEqualTo(original.Invoke(null, expected));
                    await Assert.That(actual.SequenceEqual(expected)).IsTrue();
                }
                else
                    replacement.Invoke(null, [1, 2, null]);
            }
        }

        static string OriginalBody(string name) => name switch
        {
            "RefReadonly" => "return ref @base(arg0);",
            "Instance" => "return @base(@this, arg0);",
            "RefParameters" => "@base(ref arg0, in arg1, out arg2);",
            "RefReadonlyParameter" => "@base(in arg0);",
            "OutParameters" => "return @base(arg0, out arg1, out arg2);",
            _ => "return @base(arg0);"
        };
    }

    unsafe sealed class DetourSignatureFixture
    {
        static int value;

        public static ref readonly int RefReadonly(int arg) => ref value;
        public static Span<int> EchoSpan(Span<int> arg) => arg;
        public static int* EchoPointer(int* arg) => arg;
        public static void OptionalCallbacks((int, delegate* unmanaged[Stdcall]<int, void>[])? callbacks) { }
        public static delegate* unmanaged[Cdecl]<int, int> EchoFunctionPointer(
            delegate* unmanaged[Cdecl]<int, int> arg) => arg;
        public static delegate*<ref int, in int, out int, ref readonly int, ref readonly int> EchoFunctionPointerModifiers(
            delegate*<ref int, in int, out int, ref readonly int, ref readonly int> arg) => arg;
        public static delegate* unmanaged[Stdcall, SuppressGCTransition]<int, int> EchoFunctionPointerConventions(
            delegate* unmanaged[Stdcall, SuppressGCTransition]<int, int> arg) => arg;
        public static @class @event(@class value) => value;
        public static void RefParameters(ref int byRef, in int byIn, out int byOut) =>
            byOut = byRef + byIn;
        public static void RefReadonlyParameter(ref readonly int location) { }
        public static int OutParameters(int input, out int number, out string text)
        {
            number = input;
            text = input.ToString();
            return input;
        }
        public static int Overload(int value) => value;
        public static string Overload(string value) => value;
        [System.Runtime.InteropServices.DllImport("conduit-detour-test")]
        public static extern int Native();
        public int Instance(int arg) => arg;
    }

    abstract class AbstractDetourFixture
    {
        public abstract int Abstract();
    }

    sealed class GenericDetourFixture<T>
    {
        public static T Echo(T value) => value;
    }

    sealed class @class { }
}

static class DetourAccessProbe
{
    static int Value => 1;
}
