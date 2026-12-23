namespace Conduit;

public sealed class UncompiledScriptsTests
{
    [Test]
    public async Task FailedLookupNamesTheNewestScriptThatUnityDidNotLoad()
    {
        var root = Directory.CreateTempSubdirectory("conduit-scripts-").FullName;
        try
        {
            var project = Path.Combine(root, "Project");
            var loaded = DateTimeOffset.UtcNow;
            var miss = new ToolExecutionResult { Outcome = ToolOutcome.NoTestsMatched, Diagnostic = "No tests matched 'New'." };
            Write("Project/Packages/manifest.json", 0, """{"dependencies":{"local":"file:../../Local","registry":"1.0.0"}}""");
            Write("Project/Assets/Old.cs", -1);
            Write("Project/Assets/Samples~/Hidden.cs", 9);
            Write("Project/Assets/.hidden/Hidden.cs", 9);
            Write("Project/Assets/New.png", 9);
            await Assert.That(Explain(miss)).IsNull();

            Write("Project/Assets/Tests/New.cs", 1);
            await Assert.That(Explain(miss)).Contains("Assets/Tests/New.cs");
            Write("Project/Packages/embedded/Embedded.asmdef", 2);
            await Assert.That(Explain(miss)).Contains("Packages/embedded/Embedded.asmdef");
            Write("Local/Runtime/Local.cs", 3);
            await Assert.That(Explain(miss)).Contains("../Local/Runtime/Local.cs");

            await Assert.That(Explain(new() { Outcome = ToolOutcome.TestFailed, Diagnostic = "Expected 1, but was 2." })).IsNull();

            string? Explain(ToolExecutionResult result)
                => UncompiledScripts.Explain(project, BridgeCommandKind.RunTestsEditMode, result, loaded);

            void Write(string path, int minutes, string content = "")
            {
                path = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
                File.SetLastWriteTimeUtc(path, loaded.UtcDateTime.AddMinutes(minutes));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
