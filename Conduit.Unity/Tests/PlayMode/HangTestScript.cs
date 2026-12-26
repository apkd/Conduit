#nullable enable

using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using Unity.Jobs;
using UnityEngine;

/// <summary>Hangs in the callback that HangingScriptScenarios selects. Lives here because scripts of Editor assemblies cannot be attached.</summary>
#if UNITY_7000_0_OR_NEWER
[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
public sealed class HangTestScript : MonoBehaviour
{
    // an environment variable survives a script reload
    public static volatile string Where = Environment.GetEnvironmentVariable("CONDUIT_HANG_IN") ?? "";
    public static volatile string How = ThreadAborter.StopsLoops ? "Loop" : "Sleep";
    public static volatile bool Hanging;
    // nothing depends on this script being stopped, so a failed scenario cannot block the Editor forever
    static readonly TimeSpan limit = TimeSpan.FromSeconds(75);

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void OnPlayModeStart()
    {
        HangIn();
        if (Where is nameof(Awake) or nameof(Start))
            new GameObject(nameof(HangTestScript), typeof(HangTestScript));
    }

    void Awake() => HangIn();
    void OnEnable() => StartCoroutine(Coroutine());
    void Start()
    {
        HangIn();
        AsyncVoid();
    }
    void FixedUpdate() => HangIn();
    void Update() => HangIn();
    void LateUpdate() => HangIn();
    void OnGUI() => HangIn();
    void OnDisable() => HangIn();
    void OnDestroy() => HangIn();

    static IEnumerator Coroutine()
    {
        while (true)
        {
            yield return null;
            HangIn();
        }
    }

    static async void AsyncVoid()
    {
        while (Application.isPlaying)
        {
            await Task.Yield();
            HangIn();
        }
    }

    [Test, Explicit]
    public static void HangingTest() => HangIn();

    static void HangIn([CallerMemberName] string caller = "")
    {
        if (Where != caller)
            return;

        Hanging = true;
        var time = Stopwatch.StartNew();
        switch (How)
        {
            case "Loop":
                while (time.Elapsed < limit) { }
                break;
            case "LoopThatCatchesEverything":
                while (time.Elapsed < limit)
                    try { Thread.SpinWait(1000); }
                    catch { }
                break;
            case "LoopWithoutNativeCalls":
                while (time.Elapsed < limit)
                    _ = Enumerable.Range(0, int.MaxValue).Count(static number => number < 0);
                break;
            case "Sleep":
                Thread.Sleep(limit);
                break;
            case "SlowFrame":
                Thread.Sleep(TimeSpan.FromSeconds(4));
                break;
            case "Deadlock":
                new TaskCompletionSource<int>().Task.Wait(limit);
                break;
            case "Job":
                var job = new SlowJob().Schedule();
                JobHandle.ScheduleBatchedJobs();
                Thread.Sleep(100); // the main thread would run a job that no worker has started
                job.Complete();
                break;
        }
    }

    struct SlowJob : IJob
    {
        public void Execute() => Thread.Sleep(TimeSpan.FromSeconds(30));
    }
}
