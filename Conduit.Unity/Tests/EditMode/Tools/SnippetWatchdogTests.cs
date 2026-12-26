#nullable enable

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;

#if UNITY_7000_0_OR_NEWER
[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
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

    static string[] HangNames => hangs
        .Select(static hang => hang.Name)
        .Where(static name => ThreadAborter.StopsLoops || !name.StartsWith("Loop"))
        .ToArray();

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
        Assert.That(Thread.CurrentThread.ThreadState & ~System.Threading.ThreadState.Background, Is.EqualTo(System.Threading.ThreadState.Running));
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
                return ThreadAborter.IsAbort(exception);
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

    [TestCase(true, true, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(false, false, false)]
#if ENABLE_CORECLR
    [TestCase(false, true, true)]
#endif
    public async Task StoppedSnippetFinishesItsCleanup(bool startsWithLoop, bool cleanupWaits, bool resumes)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cleanedUp = false;
        await RunAsync();
        Assert.That(cleanedUp, Is.True);

        async Task RunAsync()
        {
            var watchdog = SnippetWatchdog.Start(cancellation.Token);
            try
            {
                await Task.Yield();
                try
                {
                    Work(limit, waits: !startsWithLoop);
                }
                finally
                {
                    // the watchdog looks at the thread several times in the meantime
#if ENABLE_CORECLR
                    // An await turns finally into a catch, which Mono leaves before cleanup on Thread.Abort.
                    if (resumes)
                        await Task.Yield();
#endif
                    Work(TimeSpan.FromSeconds(resumes ? 3 : 1), cleanupWaits);
                    cleanedUp = true;
                }
                watchdog.Finish();
                Assert.Fail("The snippet was not stopped.");
            }
            catch (Exception exception) when (ThreadAborter.IsAbort(exception))
            {
                watchdog.Finish();
            }
        }

        static void Work(TimeSpan duration, bool waits)
        {
            if (waits)
                Thread.Sleep(duration);
            else
                for (var time = Stopwatch.StartNew(); time.Elapsed < duration;)
                {
#if ENABLE_CORECLR
                    SnippetLoop.Check(); // the server adds this to the loops of snippets
#endif
                }
        }
    }
}
