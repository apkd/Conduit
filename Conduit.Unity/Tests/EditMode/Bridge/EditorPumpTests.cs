#nullable enable

using System;
using System.Collections;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;

public sealed class EditorPumpTests
{
    [Test]
    public void WorkersCanWakeAnIdleEditor()
        => Assert.That(EditorWake.signalTick, Is.Not.Null, "Unity changed `EditorApplication.SignalTick` or how it marks thread-safe methods.");

    [UnityTest]
    public IEnumerator NextUpdateContinuesInsideTheUpdate()
    {
        var updates = 0;
        // runs after the connection's handler, which completes the wait
        EditorPump.Update += Count;
        try
        {
            var wait = CountUpdatesUntilResumed();
            while (!wait.IsCompleted)
                yield return null;
            Assert.That(wait.Result, Is.Zero, "The waiting code ran after the update, so it lost a pass of Unity's main loop.");
        }
        finally
        {
            EditorPump.Update -= Count;
        }

        void Count() => updates++;

        async Task<int> CountUpdatesUntilResumed()
        {
            var before = updates;
            await EditorWake.NextUpdateAsync();
            return updates - before;
        }
    }

    [UnityTest]
    public IEnumerator HandlersKeepRunningWhenOthersThrow([Values] bool aheadOfThePump)
    {
        // the test runner shares the update list, so a pump that never runs would stall it for good
        var giveUp = EditorApplication.timeSinceStartup + 20;
        var updates = 0;
        var failures = 0;
        LogAssert.ignoreFailingMessages = true;
        if (aheadOfThePump)
            EditorApplication.update = Fail + EditorApplication.update;
        else
            EditorPump.Update += Fail;
        EditorPump.Update += Count;
        try
        {
            EditorPump.Rescue();
            for (var update = 0; update < 10; update++)
                yield return null;
            Assert.That(updates, Is.GreaterThan(1));
            Assert.That(failures, Is.GreaterThan(0));
            Assert.That(EditorApplication.timeSinceStartup, Is.LessThan(giveUp));
        }
        finally
        {
            EditorPump.Update -= Count;
            EditorPump.Update -= Fail;
            EditorApplication.update -= Fail;
            LogAssert.ignoreFailingMessages = false;
        }

        void Count() => updates++;

        void Fail()
        {
            // the pump can overtake this handler before it has run at all
            if (EditorApplication.timeSinceStartup >= giveUp || aheadOfThePump && updates > 1 && failures > 0)
                return;
            failures++;
            throw new InvalidOperationException("thrown on purpose");
        }
    }
}
