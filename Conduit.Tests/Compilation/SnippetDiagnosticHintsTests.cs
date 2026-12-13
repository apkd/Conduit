using Microsoft.CodeAnalysis;

namespace Conduit;

public sealed class SnippetDiagnosticHintsTests
{
    static readonly MetadataReference[] references = [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)];

    [Test]
    [Arguments("return \"text\".Substrnig(1);", "CS1061", "Substring(int")]
    [Arguments("return \"text\"?.Substrnig(1);", "CS1061", "Substring(int")]
    [Arguments("return Math.Cieling(0.5);", "CS0117", "Ceiling(double")]
    [Arguments("using System.Texxt;\nreturn 1;", "CS0234", "System.Text")]
    [Arguments("using Systm.Text;\nreturn 1;", "CS0246", "System")]
    [Arguments("using System.Text;\nreturn new StringBuiler();", "CS0246", "System.Text.StringBuilder")]
    public async Task MisspellingsSuggestVisibleNames(string source, string code, string expected)
    {
        var result = Compile(source);
        await Assert.That(result.Errors).Contains(code);
        await Assert.That(Hints(result)).Contains(expected);
    }

    [Test]
    public async Task OnlyAccessibleMembersWithTheRightReceiverAreSuggested()
    {
        var result = Compile("""
            class Probe
            {
                public int Results => 0;
                private int ResultA => 0;
                public static int ResultB => 0;
            }
            return new Probe().Result;
            """);
        var hints = Hints(result);
        await Assert.That(hints).Contains("Results");
        await Assert.That(hints).DoesNotContain("ResultA");
        await Assert.That(hints).DoesNotContain("ResultB");
    }

    [Test]
    public async Task InaccessibleMembersExplainTheirVisibilityAndOfferTheAccessor()
    {
        var result = Compile("class Probe { int count; public int Count => count; }\nreturn new Probe().count;");
        await Assert.That(result.Errors).Contains("CS0122");
        await Assert.That(Hints(result)).Contains("private");
        await Assert.That(Hints(result)).Contains("Count");
    }

    [Test]
    public async Task PrivateConstructorsAreIdentifiedWithoutLeakingMetadataNames()
    {
        var result = Compile("class Probe { private Probe() { } }\nreturn new Probe();");
        await Assert.That(Hints(result)).Contains("Probe()");
        await Assert.That(Hints(result)).Contains("private");
    }

    [Test]
    [Arguments("foreach (var item in new Probe[1]) item.Value++;", "foreach")]
    [Arguments("using var item = new Probe(); item.Value++;", "using")]
    public async Task ReadOnlyDiagnosticsExplainTheActualDeclaration(string body, string reason)
    {
        var result = Compile("struct Probe : IDisposable { public int Value; public void Dispose() { } }\n" + body);
        await Assert.That(result.Errors).Contains("CS1654");
        await Assert.That(Hints(result)).Contains("item");
        await Assert.That(Hints(result)).Contains(reason);
    }

    [Test]
    [Arguments("Read(1, 2, 3)", "CS1501")]
    [Arguments("Read(\"bad\")", "CS1503")]
    [Arguments("Write(1)", "CS7036")]
    public async Task BadCallsShowTheAvailableSignatures(string call, string code)
    {
        var result = Compile("""
            class Probe
            {
                public static void Read(int count) { }
                public static void Read(int count, int offset) { }
                public static void Write(int count, int offset) { }
            }

            """ + "Probe." + call + ";");
        await Assert.That(result.Errors).Contains(code);
        await Assert.That(Hints(result)).Contains(call[..call.IndexOf('(')] + "(int count");
    }

    [Test]
    public async Task AGroupOfOverloadsProducesABoundedSetOfDistinctHints()
    {
        var result = Compile("return Math.Round();");
        var hints = Hints(result).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(hints).IsNotEmpty();
        await Assert.That(hints.Length).IsLessThanOrEqualTo(3);
        await Assert.That(hints.Distinct().Count()).IsEqualTo(hints.Length);
    }

    [Test]
    public async Task OnlyTheFinalErrorsAppearAfterNamespaceInference()
    {
        List<string> inferred = [];
        var result = Compile("var flags = BindingFlags.Public;\nreturn flags.ToStrng();", inferred);
        await Assert.That(inferred).Contains("System.Reflection");
        var error = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);
        await Assert.That(error.Location.GetMappedLineSpan().StartLinePosition.Line).IsEqualTo(1);
        await Assert.That(result.Errors).StartsWith(error.ToString());
        await Assert.That(Hints(result)).Contains("ToString(");
    }

    [Test]
    public async Task UnrelatedNamesLeaveTheDiagnosticUnchanged()
    {
        var result = Compile("return Math.DefinitelyNotAnExistingMember;");
        var error = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);
        await Assert.That(result.Errors).IsEqualTo(error.ToString());
    }

    static string Hints(SnippetCompilationEngine.Output result) =>
        string.Join('\n', result.Errors!.Split('\n').Skip(1));

    static SnippetCompilationEngine.Output Compile(string source, List<string>? inferred = null) =>
        SnippetCompilationEngine.Compile(
            "TestHost",
            "test.cs",
            ConduitCodeParser.Parse(source),
            references,
            ["using System;"],
            inferred ?? []
        );
}
