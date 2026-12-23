using System.Diagnostics;

namespace Conduit;

public sealed class UnityEditorCrashTests
{
    [Test]
    [Timeout(15_000)]
    public async Task ReparentedForkCannotClaimProjectOrHideFreshEditor(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-crash-");
        try
        {
            using var original = Start(project, exit: true);
            var orphan = await ForkPidAsync(original, ct);
            await original.WaitForExitAsync(ct);
            await Assert.That(CommandLine(orphan)).Contains(project.FullName);
            await Assert.That(UnityProjectEnvironmentProbe.Inspect(project.FullName).HasEditorClaim).IsFalse();

            using var replacement = Start(project, exit: false);
            await ForkPidAsync(replacement, ct);
            await Assert.That(UnityProjectEnvironmentProbe.Inspect(project.FullName).MatchedProcess?.ProcessId).IsEqualTo(replacement.Id);
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    [Timeout(20_000)]
    public async Task WatcherDrainsCopiesAfterEditorExitWithoutAnotherRestart(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit-watcher-");
        try
        {
            var launch = Guid.NewGuid();
            using var original = Start(project, exit: false, launch);
            using var output = original.StandardOutput;
            await output.ReadLineAsync(ct);
            var watch = UnityEditorLaunch.WatchExitAsync(project.FullName, launch, new(original.Id, original.StartTime));
            original.Kill(); // simulate just the parent shell crashing
            await original.WaitForExitAsync(ct);
            await watch.WaitAsync(ct);
            await Assert.That(await output.ReadLineAsync(ct)).IsNull();
            await Assert.That(UnityProjectEnvironmentProbe.Inspect(project.FullName).HasEditorClaim).IsFalse();
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    [Timeout(20_000)]
    public async Task ObserverRecoversFailedLaunchAfterLockHandoff(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = new DirectoryInfo(UnityRestartAndPreflightPolicyTests.CreateRestartProject());
        try
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
            var controller = UnityRestartAndPreflightPolicyTests.CreateRestartController(project.FullName, clock, out _);
            var launch = Guid.NewGuid();
            using var original = Start(project, exit: true, launch, inheritLock: true);
            using var output = original.StandardOutput;
            var orphan = int.Parse((await output.ReadLineAsync(ct))!);
            await original.WaitForExitAsync(ct);
            Task<ToolExecutionResult> wait;
            using (var owner = ProjectRestartLock.TryAcquire(project.FullName)!)
            {
                wait = controller.RestartAsync(project.FullName, false, null, null, ct);
                File.WriteAllText(UnityEditorLogProbe.GetRestartLogPath(project.FullName), "Starting\nCaught fatal signal - signo:6\n#0 abort\n");
                owner.BeginLaunch(launch, null);
                await Assert.That(CommandLine(orphan)).Contains(project.FullName);
                await Assert.That(UnityProjectEnvironmentProbe.Inspect(project.FullName).HasEditorClaim).IsTrue();
            }
            clock.Advance(UnityToolTimeouts.RestartStartupPollInterval);
            var result = await wait.WaitAsync(ct);
            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.NotConnected);
            await Assert.That(result.Diagnostic!).DoesNotContain(UnityEditorProcessController.RestartedProcessExitedDiagnostic);
            await Assert.That(result.Diagnostic!).Contains("Another restart is already in progress.");
            await Assert.That(result.Diagnostic!).Contains("signo:6\n#0 abort");
            await Assert.That(await output.ReadLineAsync(ct)).IsNull();
            await Assert.That(UnityProjectEnvironmentProbe.Inspect(project.FullName).HasEditorClaim).IsFalse();
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    [Timeout(20_000)]
    public async Task ForeignReplacementUsesItsOwnStartupLogAfterCrash(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = new DirectoryInfo(UnityRestartAndPreflightPolicyTests.CreateRestartProject());
        try
        {
            var launch = Guid.NewGuid();
            using var failed = Start(project, exit: true, launch);
            using var output = failed.StandardOutput;
            await output.ReadLineAsync(ct);
            await failed.WaitForExitAsync(ct);
            using (var owner = ProjectRestartLock.TryAcquire(project.FullName)!)
                owner.BeginLaunch(launch, null);

            var log = Path.Combine(project.FullName, "replacement.log");
            using var replacement = Start(project, exit: false, log: log);
            await ForkPidAsync(replacement, ct);
            File.WriteAllText(log, "## Script Compilation Error\nAssets/Broken.cs(1,1): error CS0001: Broken\n");
            var controller = UnityRestartAndPreflightPolicyTests.CreateRestartController(project.FullName, TimeProvider.System, out _);
            var result = await controller.RestartAsync(project.FullName, false, null, null, ct);

            await Assert.That(result.Outcome).IsEqualTo(ToolOutcome.CompileError);
            await Assert.That(replacement.HasExited).IsFalse();
            await Assert.That(await output.ReadLineAsync(ct)).IsNull();
        }
        finally { project.Delete(recursive: true); }
    }

    [Test]
    [Timeout(20_000)]
    public async Task DetachedWrapperReservesStartupEvenWhenTheOriginalWaiterIsGone(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = UnityRestartAndPreflightPolicyTests.CreateRestartProject();
        try
        {
            var launch = Guid.NewGuid();
            var info = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardInput = true,
                ArgumentList = { "-s", "--", "-projectPath", project },
            };
            UnityEditorLaunch.Tag(info, launch);
            using var wrapper = Process.Start(info)!;
            using (var owner = ProjectRestartLock.TryAcquire(project)!)
                owner.BeginLaunch(launch, new(int.MaxValue, DateTimeOffset.UtcNow));

            var controller = UnityRestartAndPreflightPolicyTests.CreateRestartController(project, TimeProvider.System, out _);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var wait = controller.RestartAsync(project, false, null, null, stop.Token);
            stop.Cancel();
            await wait.WaitAsync(ct);

            using var handoff = ProjectRestartLock.TryAcquire(project)!;
            await Assert.That(handoff.Launcher?.ProcessId).IsEqualTo(wrapper.Id);
            await Assert.That(handoff.PendingEditor).IsNull();
            await Assert.That(wrapper.HasExited).IsFalse();
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Test]
    [Timeout(15_000)]
    public async Task DrainOnlyTerminatesForksOfTheFailedProjectLaunch(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var project = Directory.CreateTempSubdirectory("conduit crash-");
        try
        {
            var failed = Guid.NewGuid();
            var current = Guid.NewGuid();
            using var original = Start(project, exit: true, failed);
            using var output = original.StandardOutput;
            await original.WaitForExitAsync(ct);
            var orphan = int.Parse((await output.ReadLineAsync(ct))!);

            using var otherProject = Start(project.CreateSubdirectory("other"), exit: true, failed);
            using var otherLaunch = Start(project, exit: true, Guid.NewGuid());
            using var untagged = Start(project, exit: true);
            using var replacement = Start(project, exit: false, current);
            List<int> survivors = [await ForkPidAsync(replacement, ct)];
            foreach (var process in new[] { otherProject, otherLaunch, untagged })
            {
                await process.WaitForExitAsync(ct);
                survivors.Add(await ForkPidAsync(process, ct));
            }

            await Assert.That(await UnityEditorLaunch.DrainAsync(project.FullName, current, ct)).IsFalse();
            await Assert.That(CommandLine(orphan)).Contains(project.FullName);
            await Assert.That(await UnityEditorLaunch.DrainAsync(project.FullName, failed, ct)).IsTrue();
            await Assert.That(await output.ReadLineAsync(ct)).IsNull();
            await Assert.That(await UnityEditorLaunch.DrainAsync(project.FullName, failed, ct)).IsTrue();

            await Assert.That(replacement.HasExited).IsFalse();
            foreach (var pid in survivors)
                await Assert.That(CommandLine(pid)).Contains(project.FullName);
        }
        finally { project.Delete(recursive: true); }
    }

    static Process Start(DirectoryInfo project, bool exit, Guid? launchId = null, bool inheritLock = false, string? log = null)
    {
        var executable = Path.Combine(project.FullName, "Unity");
        if (!File.Exists(executable))
            File.CreateSymbolicLink(executable, "/bin/sh");

        // the child inherits argv and a tricky comm without exec. EOF on disposal releases it.
        var script = (inheritLock ? "exec 4>\"$2/Temp/UnityLockfile\"; flock -n 4 || exit 1; " : "")
            + "echo 'Unity ) main' >/proc/self/comm; exec 3<&0; ("
            + (inheritLock ? "echo 'Worker )' >/proc/self/comm; " : "")
            + "read -r line <&3) & echo $!; "
            + (exit ? "exit" : "wait");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { "-c", script, "Unity", "-projectPath", project.FullName },
        };
        if (log != null)
        {
            info.ArgumentList.Add("-logFile");
            info.ArgumentList.Add(log);
        }
        if (launchId is { } id)
            UnityEditorLaunch.Tag(info, id);
        return Process.Start(info)!;
    }

    static async Task<int> ForkPidAsync(Process editor, CancellationToken ct)
    {
        using var output = editor.StandardOutput;
        return int.Parse((await output.ReadLineAsync(ct))!);
    }

    static string CommandLine(int pid) => File.ReadAllText($"/proc/{pid}/cmdline");
}
