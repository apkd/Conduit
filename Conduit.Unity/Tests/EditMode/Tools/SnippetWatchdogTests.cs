#nullable enable

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;

public sealed class SnippetWatchdogTests
{
    static readonly TimeSpan limit = TimeSpan.FromSeconds(8);

    static readonly (string Name, Action Hang)[] hangs =
    {
        ("Loop", static () => { for (var time = Stopwatch.StartNew(); time.Elapsed < limit;) { } }),
        ("LoopThatCatchesEverything", static () =>
        {
            for (var time = Stopwatch.StartNew(); time.Elapsed < limit;)
                try { Thread.SpinWait(1000); }
                catch { }
        }),
        ("LoopThatCallsAsyncMethods", static () =>
        {
            for (var time = Stopwatch.StartNew(); time.Elapsed < limit;)
                _ = Nothing();
            static async Task Nothing() => await Task.CompletedTask;
        }),
        ("Sleep", static () => Thread.Sleep(limit)),
        ("Deadlock", static () => new TaskCompletionSource<int>().Task.Wait(limit)),
        ("LoopWithoutNativeCalls", static () => _ = Enumerable.Range(0, int.MaxValue).Count(static number => number < 0)),
    };

    public enum Position { Start, AfterAwait, NestedAfterAwait }

    static string[] HangNames => hangs.Select(static hang => hang.Name).ToArray();

    [Test]
    public async Task CancelledSnippetThatHangsIsStopped([ValueSource(nameof(HangNames))] string name, [Values] Position position)
    {
        var hang = hangs.Single(hang => hang.Name == name).Hang;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var time = Stopwatch.StartNew();

        Assert.That(await RunAsync(), Is.True);
        Assert.That(time.Elapsed, Is.LessThan(limit - TimeSpan.FromSeconds(1)));

        // the main thread works normally again
        Assert.That(SnippetWatchdog.IsSnippetRunning, Is.False);
        await Task.Yield();
        Assert.That(Thread.CurrentThread.ThreadState, Is.EqualTo(System.Threading.ThreadState.Running));
        time.Restart();
        Thread.Sleep(200);
        Assert.That(time.ElapsedMilliseconds, Is.GreaterThan(150), "waits return immediately");

        async Task<bool> RunAsync()
        {
            var watchdog = SnippetWatchdog.Start(cancellation.Token);
            try
            {
                if (position == Position.AfterAwait)
                    await Task.Yield();
                Assert.That(SnippetWatchdog.IsSnippetRunning, Is.True);
                if (position == Position.NestedAfterAwait)
                    await HangLaterAsync();
                else
                    hang();
                watchdog.Finish();
                return false;
            }
            catch (Exception exception)
            {
                watchdog.Finish();
                return exception is ThreadAbortException;
            }
        }

        async Task HangLaterAsync()
        {
            await Task.Yield();
            hang();
        }
    }

    [Test]
    public async Task BusySnippetIsNotStoppedWithoutACancellation()
    {
        Assert.That(await RunAsync(), Is.EqualTo("finished"));

        static async Task<string> RunAsync()
        {
            var watchdog = SnippetWatchdog.Start(CancellationToken.None);
            await Task.Yield();
            Thread.Sleep(3000);
            watchdog.Finish();
            return "finished";
        }
    }
}
