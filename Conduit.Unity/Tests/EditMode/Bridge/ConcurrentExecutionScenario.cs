#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    // Both hosts exercise the same original stdio requests. The side channel only establishes
    // readiness/releases; it also works when the server and player have different filesystems.
    public static class ConcurrentExecutionScenario
    {
        static readonly TimeSpan timeout = TimeSpan.FromMinutes(1);
        const string mainThread = @"
            int MainThread() {
                GameObject.Find(""ConduitMainThreadProbe"");
                return Environment.CurrentManagedThreadId;
            }
            var entryThread = MainThread();";

        public static async Task OverlapAsync(Func<string, CancellationToken, Task<string>> execute,
            Func<string, Dictionary<string, string>, Task<string>> inspect)
        {
            using var probe = new Probe();
            var key = $"Conduit.overlap.{Guid.NewGuid():N}";
            var a = mainThread + $@"
                async Task<string> WaitForB() {{
                    var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    AppDomain.CurrentDomain.SetData(""{key}"", gate);
                    try {{
                        Debug.Log(""overlap-A-before"");
                        {probe.Connect()}
                        if (await Task.WhenAny(gate.Task, Task.Delay(60000)) != gate.Task)
                            throw new TimeoutException(""B never signalled A."");
                        if (await gate.Task != entryThread || MainThread() != entryThread)
                            throw new Exception(""A and B did not run on the Unity main thread."");
                        {WaitForRelease}
                        Debug.Log(""overlap-A-after"");
                        return ""result-A"";
                    }} finally {{ AppDomain.CurrentDomain.SetData(""{key}"", null); }}
                }}
                return WaitForB();";
            var b = mainThread + $@"
                Debug.Log(""overlap-B-before"");
                await Task.Yield();
                if (MainThread() != entryThread) throw new Exception(""B left the main thread."");
                Debug.Log(""overlap-B-after"");
                ((TaskCompletionSource<int>)AppDomain.CurrentDomain.GetData(""{key}"")).SetResult(entryThread);
                return ""result-B"";";

            var names = await RunAsync(a, b);
            if (names.A == names.B || await RunAsync(names.A, names.B) != names)
                throw new InvalidOperationException("Overlapping snippets did not retain independent reusable filenames.");

            async Task<(string A, string B)> RunAsync(string first, string second)
            {
                var pending = execute(first, default);
                using var peer = await probe.AcceptWhenRunningAsync(pending);
                var secondReply = await execute(second, default);
                CheckReply(secondReply, "B", "A");
                Require(await inspect("reflect", new() { ["mode"] = "types", ["type"] = "UnityEngine.Camera" }), "UnityEngine.Camera");
                Require(await inspect("view_il", new() { ["target"] = "int::GetHashCode()" }), "stack=");
                if (pending.IsCompleted)
                    throw new InvalidOperationException("A completed before its gate was released.");
                peer.GetStream().WriteByte(1);
                var firstReply = await pending;
                CheckReply(firstReply, "A", "B");
                return (Name(firstReply), Name(secondReply));
            }
        }

        public static async Task CancelAsync(Func<string, CancellationToken, Task<string>> execute)
        {
            using var probe = new Probe();
            var sibling = execute(mainThread + $@"
                Debug.Log(""cancel-sibling-before"");
                {probe.Connect()}
                {WaitForRelease}
                ct.ThrowIfCancellationRequested();
                if (MainThread() != entryThread) throw new Exception(""Sibling left the main thread."");
                Debug.Log(""cancel-sibling-after"");
                return ""result-sibling"";", default);
            using var siblingPeer = await probe.AcceptWhenRunningAsync(sibling);

            using var cancellation = new CancellationTokenSource();
            var victim = execute(mainThread + $@"
                Debug.Log(""cancel-victim-before"");
                {probe.Connect()}
                try {{ await Task.Delay(60000, ct); }}
                finally {{
                    Debug.Log(""cancel-victim-finally"");
                    peer.GetStream().WriteByte((byte)(ct.IsCancellationRequested && MainThread() == entryThread ? 1 : 0));
                }}", cancellation.Token);
            using var victimPeer = await probe.AcceptWhenRunningAsync(victim);
            await CancelAndCheckFinallyAsync(victim, cancellation, victimPeer);
            siblingPeer.GetStream().WriteByte(1);
            CheckReply(await sibling, "sibling", "victim");
            Require(await execute("return \"after-cancellation\";", default), "after-cancellation");
        }

        public static async Task CancelSynchronousAsync(Func<string, CancellationToken, Task<string>> execute)
        {
            await CancelAsync("if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(15))) ct.ThrowIfCancellationRequested();");
            await CancelAsync("for (var time = System.Diagnostics.Stopwatch.StartNew(); time.Elapsed.TotalSeconds < 20;) { }");
            Require(await execute("return \"after-cancellation\";", default), "after-cancellation");

            async Task CancelAsync(string work)
            {
                using var probe = new Probe();
                using var cancellation = new CancellationTokenSource();
                var victim = execute(mainThread + $@"
                    {probe.Connect(asynchronous: false)}
                    bool stopped = true;
                    try {{
                        {work}
                        stopped = false;
                    }} finally {{
                        // takes longer than the pause between two attempts to stop the snippet
                        for (var cleanup = 0; cleanup < 3; cleanup++)
                            System.Threading.Thread.Sleep(200);
                        peer.GetStream().WriteByte((byte)(stopped && ct.IsCancellationRequested && MainThread() == entryThread ? 1 : 0));
                    }}
                    return ""not cancelled"";", cancellation.Token);
                using var peer = await probe.AcceptWhenRunningAsync(victim);
                await CancelAndCheckFinallyAsync(victim, cancellation, peer);
            }
        }

        static async Task CancelAndCheckFinallyAsync(Task<string> victim, CancellationTokenSource cancellation, TcpClient peer)
        {
            cancellation.Cancel();
            try
            {
                throw new InvalidOperationException("The cancelled MCP call returned normally: " + await victim);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }

            var signal = new byte[1];
            var read = peer.GetStream().ReadAsync(signal, 0, 1);
            if (await Task.WhenAny(read, Task.Delay(timeout)) != read || await read != 1 || signal[0] != 1)
                throw new InvalidOperationException("The original MCP cancellation did not reach the snippet's main-thread finally.");
        }

        const string WaitForRelease = @"
            if (await peer.GetStream().ReadAsync(new byte[1], 0, 1) != 1)
                throw new Exception(""Probe closed before release."");";

        static void CheckReply(string reply, string owner, string other)
        {
            Require(reply, "result-" + owner);
            Require(reply, owner + "-before");
            Require(reply, owner + "-after");
            if (reply.Contains(other + "-") || reply.Contains("result-" + other))
                throw new InvalidOperationException($"Request {owner} received output from {other}:\n{reply}");
        }

        static void Require(string reply, string text)
        {
            if (!reply.Contains(text))
                throw new InvalidOperationException($"Missing '{text}':\n{reply}");
        }

        static string Name(string reply) => Regex.Match(reply, @"^NAME: `([^`]+)`") is { Success: true } match
            ? match.Groups[1].Value : throw new InvalidOperationException("Missing snippet filename: " + reply);

        sealed class Probe : IDisposable
        {
            readonly TcpListener listener = new(IPAddress.Loopback, 0);

            internal Probe() => listener.Start();

            internal string Connect(bool asynchronous = true) => $@"
                using var peer = new System.Net.Sockets.TcpClient();
                {(asynchronous ? "await peer.ConnectAsync" : "peer.Connect")}(""127.0.0.1"", {((IPEndPoint)listener.LocalEndpoint).Port});";

            internal async Task<TcpClient> AcceptWhenRunningAsync(Task<string> request)
            {
                var accept = listener.AcceptTcpClientAsync();
                var first = await Task.WhenAny(accept, request, Task.Delay(timeout));
                if (first == request)
                    throw new InvalidOperationException("Snippet returned before signalling readiness: " + await request);
                if (first != accept)
                    throw new TimeoutException("The pending snippet never signalled readiness.");
                return await accept;
            }

            public void Dispose() => listener.Stop();
        }
    }
}
