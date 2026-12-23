#nullable enable

#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using UnityEngine;

public sealed partial class ConduitMcpEndToEndTests
{
    [Test]
    public async Task ExecuteCode_LongSnippetIsCollectedLater()
    {
        using var impatient = await StartImpatientAsync("8");

        var early = await RunAsync(impatient, "await Task.Delay(10000); Debug.Log(\"almost\"); return 6 * 7;");
        Assert.That(early.IsError, Is.False, early.Text);
        var collect = FindFollowUp(early.Text, "Collect");

        McpToolCallResult reply;
        do
            reply = await RunAsync(impatient, collect);
        while (reply.Text.Contains(collect));

        Assert.That(reply.Text, Does.Contain("42").And.Contain("almost"));
        Assert.That((await RunAsync(impatient, collect)).IsError, Is.True);
    }

    [Test]
    public async Task ExecuteCode_EndlessLoopCanBeStopped()
    {
        using var impatient = await StartImpatientAsync("12");

        // the snippet blocks the thread that this test would continue on. it ends by itself if the test fails.
        var reply = await Task.Run(async () =>
        {
            var early = await RunAsync(impatient, "for (var time = System.Diagnostics.Stopwatch.StartNew(); time.Elapsed.TotalSeconds < 60;) { } return \"ended\";");
            return await RunAsync(impatient, FindFollowUp(early.Text, "Cancel"));
        });

        Assert.That(reply.IsError, Is.True, reply.Text);
        Assert.That(reply.Text, Does.Contain("MCP stopped the cancelled snippet").And.Not.Contain("ended"));
        Assert.That((await RunAsync(impatient, "return \"works\";")).Text, Does.Contain("works"));
    }

    [Test]
    public async Task ExecuteCode_DialogIsAnsweredWithCancel()
    {
        if (Application.isBatchMode)
            Assert.Ignore("Unity shows no dialogs in batch mode.");

        var reply = await RunAsync(client, "return UnityEditor.EditorUtility.DisplayDialog(\"Conduit test\", \"Continue?\", \"Yes\", \"No\") ? \"yes\" : \"no\";");

        Assert.That(reply.Text, Does.Contain("no").And.Contain("Responded \"Cancel\" to the Unity \"Conduit test\" dialog"));
    }

    async Task<McpStdioTestClient> StartImpatientAsync(string clientSideTimeout)
    {
        var impatient = await McpStdioTestClient.StartAsync(StartupTimeout, "--client-side-timeout", clientSideTimeout);
        // the first snippet loads the compiler. on a slow disk, that can take longer than this client waits.
        while ((await RunAsync(impatient, "return 0;")).IsError) { }
        return impatient;
    }

    Task<McpToolCallResult> RunAsync(McpStdioTestClient target, string snippet)
        => target.CallToolAsync("execute_code", new Dictionary<string, object?> { ["projectPath"] = projectPath, ["snippet"] = snippet });

    static string FindFollowUp(string reply, string call)
    {
        var match = Regex.Match(reply, call + "\\(\"[^\"]+\"\\);");
        Assert.That(match.Success, Is.True, reply);
        return match.Value;
    }
}
#endif
