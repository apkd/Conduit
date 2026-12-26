#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Conduit;
using UnityEditor;

/// <summary>
/// Lets scripts hang in Play Mode and stops them through the MCP server.
/// A test run would keep Conduit from pausing, so these scenarios run on their own. Start them from a snippet.
/// </summary>
public static class HangingScriptScenarios
{
    static readonly string anyHang = ThreadAborter.StopsLoops ? "Loop" : "Sleep";

    static readonly (string Where, string How, int Objects)[] frames =
    {
        ("Update", "Loop", 1),
        ("Update", "LoopThatCatchesEverything", 1),
        ("Update", "LoopWithoutNativeCalls", 1),
        ("Update", "Sleep", 1),
        ("Update", "Deadlock", 1),
        ("Update", anyHang, 3),
        ("FixedUpdate", anyHang, 1),
        ("LateUpdate", anyHang, 1),
        ("Coroutine", anyHang, 1),
        ("AsyncVoid", anyHang, 1),
    };

    static readonly string resultsPath = Path.GetFullPath("Temp/hanging-script-results.txt");
    static readonly string resultsBeforeReloadPath = resultsPath + ".before-reload";

    /// <summary>Returns the path of the file that receives all replies when the scenarios end. No Unity tool may run until then.</summary>
    public static string RunDetached(string filter = "")
    {
        File.Delete(resultsPath);
        Start(new(), filter, static run => run.AllAsync());
        return resultsPath;
    }

    [InitializeOnLoadMethod]
    static void ContinueAfterReload()
    {
        if (!File.Exists(resultsBeforeReloadPath))
            return;

        var results = File.ReadAllText(resultsBeforeReloadPath);
        File.Delete(resultsBeforeReloadPath);
        Start(new(results), "", static run => run.AfterReloadAsync());
    }

    static void Start(StringBuilder results, string filter, Func<Run, Task> scenarios)
    {
        var client = McpStdioTestClient.StartAsync(TimeSpan.FromSeconds(30));
        _ = Task.Run(async () =>
        {
            try
            {
                using var started = await client;
                await scenarios(new(started, results, filter));
            }
            catch (Exception exception)
            {
                results.AppendLine($"FAILED {exception}");
            }
            File.WriteAllText(resultsPath + ".tmp", results.ToString());
            File.Move(resultsPath + ".tmp", resultsPath);
        });
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class Run
    {
        static readonly Type script = Type.GetType("HangTestScript, Conduit.Tests.PlayMode", throwOnError: true)!;
        readonly McpStdioTestClient client;
        readonly StringBuilder results;
        readonly string filter;
        readonly string projectPath = ConduitProjectIdentity.GetProjectPath();

        internal Run(McpStdioTestClient client, StringBuilder results, string filter)
            => (this.client, this.results, this.filter) = (client, results, filter);

        internal async Task AllAsync()
        {
            foreach (var (where, how, objects) in frames.Where(static frame => ThreadAborter.StopsLoops || !frame.How.StartsWith("Loop")))
                await ScenarioAsync($"{where} {how} {objects}", async () =>
                {
                    await CallAsync("playmode");
                    await CallAsync("execute_code", ("snippet",
                        $"for (int i = 0; i < {objects}; i++) new GameObject(\"Hang\", typeof(HangTestScript)); return Application.isPlaying;"));
                    Hang(where, how);
                    await StopAsync("MCP stopped `HangTestScript", "Play Mode is paused.", objects);
                });

            await ScenarioAsync("OnGUI", async () =>
            {
                await CallAsync("playmode");
                await CallAsync("execute_code", ("snippet", "return new GameObject(\"Hang\", typeof(HangTestScript)).name;"));
                Hang("OnGUI", anyHang);
                var first = CallAsync("screenshot", ("target", "game_view")); // draws the Game view, even if it is hidden
                await StopAsync("MCP stopped `HangTestScript", "Play Mode is paused.", usable: false);
                var second = CallAsync("screenshot", ("target", "game_view"));
                await StopAsync("MCP stopped `HangTestScript", "so Unity left Play Mode.");
                await Task.WhenAll(first, second);
            });

            foreach (var where in new[] { "OnPlayModeStart", "Awake", "Start" })
                await ScenarioAsync($"entering {where}", async () =>
                {
                    Hang(where, anyHang);
                    var entering = CallAsync("playmode");
                    await StopAsync("MCP stopped `HangTestScript.HangIn", "Play Mode is paused.");
                    await entering;
                });

            foreach (var where in new[] { "OnDisable", "OnDestroy" })
                await ScenarioAsync($"leaving {where}", async () =>
                {
                    await CallAsync("playmode");
                    await CallAsync("execute_code", ("snippet", "return new GameObject(\"Hang\", typeof(HangTestScript)).name;"));
                    Hang(where, anyHang);
                    var leaving = CallAsync("editmode");
                    await StopAsync("MCP stopped `HangTestScript.HangIn", "Unity is in Edit Mode.");
                    await leaving;
                });

            await ScenarioAsync("test run", async () =>
            {
                Hang("HangingTest", anyHang);
                var tests = CallAsync("run_tests_playmode", ("testFilter", "HangTestScript.HangingTest"));
                await StopAsync("MCP stopped the hanging test.", "The test run reports it as failed.");
                Check(!(await tests).Contains("Passed"), "test failed");
            });

            await ScenarioAsync("waiting call", async () =>
            {
                await CallAsync("playmode");
                await CallAsync("execute_code", ("snippet", "return new GameObject(\"Hang\", typeof(HangTestScript)).name;"));
                Hang("Update", anyHang);
                Check((await CallAsync("show", ("query", "/Hang"))).Contains("MCP cancelled this `show` call."), "waiting call");
                await StopAsync("MCP stopped `HangTestScript.HangIn", "Play Mode is paused.");
            });

            await ScenarioAsync("job", async () =>
            {
                await CallAsync("playmode");
                await CallAsync("execute_code", ("snippet", "return new GameObject(\"Hang\", typeof(HangTestScript)).name;"));
                Hang("Update", "Job");
                await StopAsync("Unity is still busy", ThreadAborter.StopsLoops ? "Burst job" : "endless loops", usable: false);
                Hang("", "");
                await Task.Delay(TimeSpan.FromSeconds(25));
                await CheckUsableAsync();
            });

            await ScenarioAsync("slow frames", async () =>
            {
                await CallAsync("playmode");
                await CallAsync("execute_code", ("snippet", "return new GameObject(\"Hang\", typeof(HangTestScript)).name;"));
                Hang("Update", "SlowFrame");
                await Task.Delay(TimeSpan.FromSeconds(3));
                var reply = await CallAsync("playmode", ("paused", true));
                Check(reply.Contains("Paused: yes") && !reply.Contains("MCP stopped"), "paused normally");
                await CheckUsableAsync();
            });

            // must be the last one, because the reload ends this method. AfterReloadAsync continues.
            await ScenarioAsync("entering Awake after a script reload", async () =>
            {
                await CallAsync("execute_code", ("snippet",
                    "SessionState.SetInt(\"HangTest\", (int)EditorSettings.enterPlayModeOptions); EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None; "
                    + "Environment.SetEnvironmentVariable(\"CONDUIT_HANG_IN\", \"Awake\");"));
                File.WriteAllText(resultsBeforeReloadPath, results.ToString());
                _ = CallAsync("playmode");
                await Task.Delay(-1);
            });
        }

        internal async Task AfterReloadAsync()
        {
            await StopAsync("MCP stopped `HangTestScript.HangIn", "Play Mode is paused.");
            await CallAsync("execute_code", ("snippet",
                "EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)SessionState.GetInt(\"HangTest\", 0); Environment.SetEnvironmentVariable(\"CONDUIT_HANG_IN\", null);"));
            Hang("", "");
            await CallAsync("editmode");
        }

        async Task ScenarioAsync(string name, Func<Task> run)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, filter))
                return;
            results.AppendLine($"=== {name}");
            await run();
            Hang("", "");
            await CallAsync("editmode");
        }

        async Task StopAsync(string expectedStop, string expectedOutcome, int scripts = 1, bool usable = true)
        {
            // a test run needs several seconds to start its first test
            for (var tries = 0; tries < 300 && script.GetField("Hanging")!.GetValue(null) is not true; tries++)
                await Task.Delay(100);
            await Task.Delay(TimeSpan.FromSeconds(4));
            Check((await CallAsync("status")).Contains("paused=true"), "status");
            Check((await CallAsync("playmode", ("paused", true))).Contains("repeat this call"), "prompt");
            // the script would hang again in the next frame if Conduit did not pause
            var reply = await CallAsync("playmode", ("paused", true));
            Check(reply.StartsWith(expectedStop) && (scripts == 1 || reply.Contains($" {scripts} times.")), "stop");
            Check(reply.Contains(expectedOutcome), "outcome");
            if (usable)
                await CheckUsableAsync();
        }

        // a wait that returns immediately would also keep Unity from ever finishing a script reload
        async Task CheckUsableAsync()
            => Check((await CallAsync("execute_code", ("snippet",
                "var time = System.Diagnostics.Stopwatch.StartNew(); System.Threading.Thread.Sleep(200); return time.ElapsedMilliseconds > 150 ? \"usable\" : \"broken\";")))
                .Contains("\nusable"), "usable");

        static void Hang(string where, string how)
        {
            script.GetField("Hanging")!.SetValue(null, false);
            script.GetField("How")!.SetValue(null, how);
            script.GetField("Where")!.SetValue(null, where);
        }

        void Check(bool passed, string what) => results.AppendLine($"{(passed ? "passed" : "FAILED")} {what}");

        async Task<string> CallAsync(string tool, params (string Name, object Value)[] arguments)
        {
            var all = new Dictionary<string, object?> { ["projectPath"] = projectPath };
            foreach (var (name, value) in arguments)
                all[name] = value;
            var time = System.Diagnostics.Stopwatch.StartNew();
            var result = await client.CallToolAsync(tool, all);
            lock (results)
                results.AppendLine($"[{tool} {string.Join(" ", arguments.Select(static argument => argument.Value))} {time.Elapsed.TotalSeconds:0.0}s{(result.IsError ? " error" : "")}] {result.Text}");
            return result.Text;
        }
    }
}
