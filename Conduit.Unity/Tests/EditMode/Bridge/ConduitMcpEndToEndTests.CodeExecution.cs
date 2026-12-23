#nullable enable

#if UNITY_EDITOR
using System;
using System.IO;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using UnityEditor;

public sealed partial class ConduitMcpEndToEndTests
{
    [Test]
    public Task ExecuteCode_ConcurrentCallsWaitForEachOtherAndIsolateOutput()
        => ConcurrentExecutionScenario.OverlapAsync(ExecuteSnippetAsync, async (tool, args) =>
        {
            var arguments = Args(("projectPath", projectPath));
            foreach (var pair in args)
                arguments.Add(pair.Key, pair.Value);
            var result = await client.CallToolAsync(tool, arguments);
            AssertSuccessful(result);
            return result.Text;
        });

    [Test]
    public async Task ExecuteCode_AwaitsReturnedTasks([Values("", "await Task.Yield();\n")] string prefix)
    {
        AssertSuccessful(await Execute("async Task<int> Work() { await Task.Delay(20); return 424242; } return Work();"), "424242");
        AssertSuccessful(await Execute("async ValueTask<int> Work() { await Task.Delay(20); return 434343; } return Work();"), "434343");

        var delay = await Execute("return Task.Delay(20);");
        AssertSuccessful(delay);
        Assert.That(delay.Text, Does.Not.Contain("VoidTaskResult"));

        var failure = await Execute("async Task Work() { await Task.Delay(20); throw new Exception(\"late failure\"); } return Work();");
        Assert.That(failure.IsError, Is.True);
        Assert.That(failure.Text, Does.Contain("late failure"));

        AssertSuccessful(await Execute("return Resources.UnloadUnusedAssets();"));
        AssertSuccessful(await Execute("return Task.Run(async () => { await Task.Delay(20); return 444444; }).ConfigureAwait(false);"), "444444");

        var endless = await Execute("var self = new TaskCompletionSource<object>(); self.SetResult(self.Task); return self.Task;");
        Assert.That(endless.IsError, Is.True);
        Assert.That(endless.Text, Does.Contain("contains itself"));

        Task<McpToolCallResult> Execute(string snippet)
            => client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(("projectPath", projectPath), ("snippet", prefix + snippet))
            );
    }

    [Test]
    public async Task ExecuteCode_DrivesWhatAnIdleEditorLeavesWaiting()
    {
        const string snippet
            = "var time = System.Diagnostics.Stopwatch.StartNew();\n"
              + "for (var i = 0; i < 100; i++) await Task.Yield();\n"
              + "for (var i = 0; i < 100; i++) await Task.Run(() => i);\n"
              + "for (var i = 0; i < 5; i++) await Awaitable.NextFrameAsync();\n"
              + "for (var i = 0; i < 5; i++) await Awaitable.EndOfFrameAsync();\n"
              + "if (Application.isPlaying) await Awaitable.FixedUpdateAsync();\n"
              + "await Awaitable.WaitForSecondsAsync(0.1f);\n"
              + "var called = new TaskCompletionSource<bool>();\n"
              + "EditorApplication.delayCall += () => called.SetResult(true);\n"
              + "await called.Task;\n"
              + "return time.Elapsed.TotalSeconds < 5 ? \"in time\" : $\"took {time.Elapsed}\";";
        AssertSuccessful(await Execute(snippet), "in time");

        var never = await Execute("await Awaitable.FixedUpdateAsync();");
        Assert.That(never.IsError, Is.True);
        Assert.That(never.Text, Does.Contain("Edit Mode"));

        Task<McpToolCallResult> Execute(string code)
            => client.CallToolAsync(BridgeCommandTypes.ExecuteCode, Args(("projectPath", projectPath), ("snippet", code)));
    }

    [Test]
    public async Task ExecuteCode_SupportsRecordsAndRequiredMembers()
    {
        const string snippet
            = "record Pair(int X) { public required int Y { get; init; } }\n"
              + "var pair = new Pair(1) { Y = 20 };\n"
              + "return (pair with { X = 300 }).X + pair.Y;";

        var result = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(("projectPath", projectPath), ("snippet", snippet))
        );

        AssertSuccessful(result, "320");
    }

    [Test]
    public Task ExecuteCode_ConcurrentCancellationStopsOnlyItsOriginalRequest()
        => ConcurrentExecutionScenario.CancelAsync(ExecuteSnippetAsync);

    [Test]
    public Task ExecuteCode_ConcurrentCancellationReachesBlockedMainThread()
        => Task.Run(() => ConcurrentExecutionScenario.CancelSynchronousAsync(ExecuteSnippetAsync));

    async Task<string> ExecuteSnippetAsync(string snippet, System.Threading.CancellationToken ct)
    {
        var result = await client.CallToolAsync(BridgeCommandTypes.ExecuteCode,
            Args(("projectPath", projectPath), ("snippet", snippet)), ct: ct);
        AssertSuccessful(result);
        return result.Text;
    }

    [Test]
    [Order(14)]
    public async Task ExecuteCode_AutoInfersMissingNamespaceAndKeepsSuccessSilent()
    {
        const string snippet = "return BindingFlags.Public.ToString();";

        var first = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", snippet)
            )
        );

        var second = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", snippet)
            )
        );

        AssertSuccessful(first, "Public");
        AssertSuccessful(second, "Public");
        Assert.That(first.Text, Does.Not.Contain("Retried with inferred namespaces"));
        Assert.That(second.Text, Does.Not.Contain("Retried with inferred namespaces"));
    }

    [Test]
    [Order(15)]
    public async Task ExecuteCode_AutoInfersMultipleNamespacesInSingleRetry()
    {
        const string snippet = "return Regex.IsMatch(typeof(MethodInfo).Name, \"^Method\").ToString();";

        var result = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", snippet)
            )
        );

        AssertSuccessful(result, "true");
        Assert.That(result.Text, Does.Not.Contain("Retried with inferred namespaces"));
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_ImportsConduitHelpers()
    {
        const string snippet = "return Search<Camera>(\"Main Camera\").name + \":\" + Reflect.Type(\"UnityEngine.Camera\").Name;";

        var result = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", snippet)
            )
        );

        AssertSuccessful(result, "Main Camera:Camera");
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_SupportsTypedUsingDeclarations()
    {
        var marker = Guid.NewGuid().ToString("N");
        foreach (var prefix in new[] { string.Empty, "_ = 0;\n" })
        {
            var snippet = prefix
                + "using System.IO.MemoryStream stream = new();\n"
                + "if (!stream.CanRead) throw new InvalidOperationException();\n"
                + $"return \"{marker}\";";
            var result = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(("projectPath", projectPath), ("snippet", snippet))
            );

            AssertSuccessful(result, marker);
        }
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_SelectsSyncWrapperUnlessTopLevelAwaitRequiresAsync()
    {
        const string refSnippet
            = "var value = 1; ref var alias = ref value; alias = 7; return value;";
        const string nestedAsyncSnippet
            = "async Task TouchAsync() { await Task.CompletedTask; }\n"
              + "TouchAsync().GetAwaiter().GetResult();\n"
              + "var value = 2; ref var alias = ref value; alias = 8; return value;";
        const string topLevelAwaitSnippet
            = "await Task.Yield();\n"
              + "if (false) return;\n"
              + "return BindingFlags.Public.ToString();";
        const string asyncNoResultSnippet = "await Task.Yield(); return;";

        var refResult = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(("projectPath", projectPath), ("snippet", refSnippet))
        );
        var nestedAsyncResult = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(("projectPath", projectPath), ("snippet", nestedAsyncSnippet))
        );
        var topLevelAwaitResult = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(("projectPath", projectPath), ("snippet", topLevelAwaitSnippet))
        );
        var asyncNoResult = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(("projectPath", projectPath), ("snippet", asyncNoResultSnippet))
        );

        AssertSuccessful(refResult, "7");
        AssertSuccessful(nestedAsyncResult, "8");
        AssertSuccessful(topLevelAwaitResult, "Public");
        AssertSuccessful(asyncNoResult);
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_RerunsNamedSnippetWithoutRecompiling()
    {
        var counterPath = Path.Combine(Path.GetTempPath(), $"ConduitExecuteCodeCounter_{Guid.NewGuid():N}.txt");
        var snippet
            = "var p = @\""
              + counterPath.Replace("\"", "\"\"")
              + "\"; var n = File.Exists(p) ? int.Parse(File.ReadAllText(p)) : 0; "
              + "File.WriteAllText(p, (++n).ToString()); return n;";
        try
        {
            var first = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", snippet)
                )
            );
            var snippetFileName = GetSnippetFileName(first.Text);
            var assemblyPath = Path.Combine(
                editorProjectPath,
                ConduitSnippetStorage.PreserveSnippets ? "Library" : "Temp",
                "Conduit",
                Path.ChangeExtension(snippetFileName, ".dll")
            );
            Assert.That(File.Exists(assemblyPath), Is.True, assemblyPath);
            var assemblyWriteTime = File.GetLastWriteTimeUtc(assemblyPath);

            var rerun = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", snippetFileName)
                )
            );
            var missing = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", "2147483647.cs")
                )
            );

            Assert.That(first.Text, Is.EqualTo($"NAME: `{snippetFileName}`\n1"));
            Assert.That(rerun.Text, Is.EqualTo($"NAME: `{snippetFileName}`\n2"));
            Assert.That(File.GetLastWriteTimeUtc(assemblyPath), Is.EqualTo(assemblyWriteTime));
            Assert.That(missing.Text, Does.Contain("does not exist"));
            Assert.That(missing.Text, Does.Not.StartWith("NAME: `"));
        }
        finally
        {
            if (File.Exists(counterPath))
                File.Delete(counterPath);
        }
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_PreservesSnippetsWhenEnabled()
    {
        bool hadPreference = EditorPrefs.HasKey(ConduitSnippetStorage.PreservePreferenceKey);
        bool previousPreference = ConduitSnippetStorage.PreserveSnippets;
        string? snippetFileName = null;
        var storageRoot = Path.Combine(editorProjectPath, "Library", "Conduit");
        try
        {
            await SetPreserveSnippetsAsync(true);
            var marker = Guid.NewGuid().ToString("N");
            var result = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", $"return \"{marker}\";")
                )
            );
            snippetFileName = GetSnippetFileName(result.Text);

            AssertSuccessful(result, marker);
            Assert.That(File.Exists(Path.Combine(storageRoot, snippetFileName)), Is.True);
            Assert.That(
                File.Exists(
                    Path.Combine(
                        storageRoot,
                        Path.ChangeExtension(snippetFileName, ".dll")
                    )
                ),
                Is.True
            );
        }
        finally
        {
            await SetPreserveSnippetsAsync(hadPreference && previousPreference);
            if (!hadPreference)
                EditorPrefs.DeleteKey(ConduitSnippetStorage.PreservePreferenceKey);

            if (snippetFileName is not null)
                foreach (var extension in new[] { ".cs", ".dll", ".pdb" })
                    File.Delete(
                        Path.Combine(
                            storageRoot,
                            Path.ChangeExtension(snippetFileName, extension)
                        )
                    );
        }
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_InvokesServerCompiledSnippetWithoutUnityCompilation()
    {
        var marker = Guid.NewGuid().ToString("N");
        var snippet
            = $"return \"{marker}:\" + Environment.StackTrace.Contains(\"UnityEditor.Compilation.AssemblyBuilder\").ToString();";

        var result = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", snippet)
            )
        );

        AssertSuccessful(result, marker + ":False");
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_SupportsBareReturnsWithoutMaskingNestedErrors()
    {
        const string mixedSnippet
            = "var g = GameObject.Find(\"Main Camera\");\n"
              + "if (!g)\n"
              + "    return;\n"
              + "return BindingFlags.Public + \":\" + g.name;";
        const string noResultSnippet
            = "if (GameObject.Find(\"Main Camera\"))\n"
              + "    return;\n"
              + "throw new InvalidOperationException();";

        var mixed = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", mixedSnippet)
            )
        );
        var cachedMixed = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", mixedSnippet)
            )
        );
        var noResult = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", noResultSnippet)
            )
        );
        var nestedFailure = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", "object Broken() { return; }\nreturn Broken();")
            )
        );
        var lambdaFailure = await client.CallToolAsync(
            BridgeCommandTypes.ExecuteCode,
            Args(
                ("projectPath", projectPath),
                ("snippet", "Func<object> broken = () => { return; };\nreturn broken();")
            )
        );

        AssertSuccessful(mixed, "Public:Main Camera");
        AssertSuccessful(cachedMixed, "Public:Main Camera");
        AssertSuccessful(noResult);
        Assert.That(noResult.Text, Is.EqualTo($"NAME: `{GetSnippetFileName(noResult.Text)}`"));
        Assert.That(nestedFailure.Text, Does.Contain("CS0126"));
        Assert.That(lambdaFailure.Text, Does.Contain("CS0126"));
        Assert.That(nestedFailure.Text, Does.Not.StartWith("NAME: `"));
        Assert.That(lambdaFailure.Text, Does.Not.StartWith("NAME: `"));
    }

    [Test]
    [Order(16)]
    public async Task ExecuteCode_CoversSuccessCacheRuntimeFailureAndCompileFailure()
    {
        var runtimeTogglePath = Path.Combine(Path.GetTempPath(), $"ConduitExecuteCode_{Guid.NewGuid():N}.flag");
        var snippet
            = "return File.Exists(@\""
              + runtimeTogglePath.Replace("\"", "\"\"")
              + "\")"
              + " ? System.Int32.Parse(\"abc\")"
              + " : System.Math.Abs(-5);";
        try
        {
            var success = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", snippet)
                )
            );

            var cachedSuccess = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", snippet)
                )
            );

            File.WriteAllText(runtimeTogglePath, string.Empty);
            var snippetFileName = GetSnippetFileName(success.Text);
            var runtimeFailure = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", snippetFileName)
                )
            );

            var compileFailure = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", "namespace Rejected { }")
                )
            );
            var unsupportedCompileFailure = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", "return bindingFlags;")
                )
            );
            var retryFailure = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(
                    ("projectPath", projectPath),
                    ("snippet", "return BindingFlags.MissingMember.ToString();")
                )
            );

            AssertSuccessful(success, "5");
            AssertSuccessful(cachedSuccess, "5");
            Assert.That(GetSnippetFileName(cachedSuccess.Text), Is.EqualTo(snippetFileName));
            Assert.That(GetSnippetFileName(runtimeFailure.Text), Is.EqualTo(snippetFileName));
            AssertTextContainsAny(runtimeFailure.Text, "FormatException", "Input string");
            AssertTextContainsAny(compileFailure.Text, "Namespace declarations are not supported", "execute_code(");
            Assert.That(compileFailure.Text, Does.Not.StartWith("NAME: `"));
            Assert.That(unsupportedCompileFailure.Text, Does.Contain("bindingFlags"));
            Assert.That(unsupportedCompileFailure.Text, Does.Not.Contain("Retried with inferred namespaces"));
            Assert.That(retryFailure.Text, Does.Contain("Retried with inferred namespaces: System.Reflection."));
            Assert.That(retryFailure.Text, Does.Contain("MissingMember"));
        }
        finally
        {
            if (File.Exists(runtimeTogglePath))
                File.Delete(runtimeTogglePath);
        }
    }

    [Test]
    [Order(17)]
    public async Task ScriptFilesSupportArbitraryNamesAndEditsAcrossCodeTools()
    {
        const string methodName = "ConduitMcpEndToEndTests.DetourProbe";
        var marker = Guid.NewGuid().ToString("N");
        var storageRoot = Path.Combine(
            editorProjectPath,
            ConduitSnippetStorage.PreserveSnippets ? "Library" : "Temp",
            "Conduit"
        );
        var customFileName = $"Shared Script {marker}.cs";
        var customPath = Path.Combine(storageRoot, customFileName);
        Directory.CreateDirectory(storageRoot);
        File.WriteAllText(customPath, $"return 303; // {marker}");

        try
        {
            var customExecution = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(("projectPath", projectPath), ("snippet", customFileName))
            );
            AssertSuccessful(customExecution, "303");
            Assert.That(customExecution.Text, Does.StartWith($"NAME: `{customFileName}`\n"));

            var customDetour = await CallDetourAsync(methodName, customFileName);
            AssertSuccessful(customDetour, "Detoured", methodName);
            Assert.That(DetourProbe(1), Is.EqualTo(303));
            AssertSuccessful(
                await CallDetourAsync(methodName, "restore"),
                "Restored the original implementation"
            );

            // both tools must discard results derived from the first version of this shared file.
            File.WriteAllText(customPath, $"return 304; // {marker}");
            var editedExecution = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(("projectPath", projectPath), ("snippet", customFileName))
            );
            var editedDetour = await CallDetourAsync(methodName, customFileName);
            AssertSuccessful(editedExecution, "304");
            AssertSuccessful(editedDetour, "Detoured", methodName);
            Assert.That(DetourProbe(1), Is.EqualTo(304));
            AssertSuccessful(
                await CallDetourAsync(methodName, "restore"),
                "Restored the original implementation"
            );

            var executeSource = $"return 101; // {Guid.NewGuid():N}";
            var executeResult = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(("projectPath", projectPath), ("snippet", executeSource))
            );
            var executeFileName = GetSnippetFileName(executeResult.Text);
            var executeDetour = await CallDetourAsync(methodName, executeFileName);
            AssertSuccessful(executeDetour, "Detoured", methodName);
            Assert.That(DetourProbe(1), Is.EqualTo(101));
            AssertSuccessful(
                await CallDetourAsync(methodName, "restore"),
                "Restored the original implementation"
            );

            var detourSource = $"return 202; // {Guid.NewGuid():N}";
            var detourResult = await CallDetourAsync(methodName, detourSource);
            AssertSuccessful(detourResult, "Detoured", methodName);
            var detourFileName = GetSnippetFileName(detourResult.Text);
            Assert.That(DetourProbe(1), Is.EqualTo(202));
            AssertSuccessful(
                await CallDetourAsync(methodName, "restore"),
                "Restored the original implementation"
            );

            var detourExecution = await client.CallToolAsync(
                BridgeCommandTypes.ExecuteCode,
                Args(("projectPath", projectPath), ("snippet", detourFileName))
            );
            AssertSuccessful(detourExecution, "202");
        }
        finally
        {
            await CallDetourAsync(methodName, "restore");
            File.Delete(customPath);
        }
    }

}
#endif
