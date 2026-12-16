namespace Conduit;

public sealed class ProjectRestartLockTests
{
    [Test]
    public async Task LockHandoffDistinguishesLauncherFromEditorAndRetainsLaunchAfterStartup()
    {
        string projectPath = Path.Combine(Path.GetTempPath(), $"conduit-restart-{Guid.NewGuid():N}");
        try
        {
            var editor = new UnityEditorProcessRuntimeInfo(32, DateTimeOffset.UtcNow);
            var launch = Guid.NewGuid();
            var launcher = editor with { ProcessId = 31 };
            using (var first = ProjectRestartLock.TryAcquire(projectPath)!)
            {
                await Assert.That(ProjectRestartLock.IsHeld(projectPath)).IsTrue();
                await Assert.That(ProjectRestartLock.TryAcquire(projectPath)).IsNull();
                first.BeginLaunch(launch, launcher);
            }
            await Assert.That(ProjectRestartLock.IsHeld(projectPath)).IsFalse();
            using (var next = ProjectRestartLock.TryAcquire(projectPath)!)
            {
                await Assert.That(next.Launcher).IsEqualTo(launcher);
                await Assert.That(next.PendingEditor).IsNull();
                next.Remember(editor);
            }
            using (var observer = ProjectRestartLock.TryAcquire(projectPath)!)
            {
                await Assert.That(observer.Launcher).IsNull();
                await Assert.That(observer.PendingEditor).IsEqualTo(editor);
                observer.Clear();
            }
            using var recovery = ProjectRestartLock.TryAcquire(projectPath)!;
            await Assert.That(recovery.HasPendingStartup).IsFalse();
            await Assert.That(recovery.LaunchId).IsEqualTo(launch);
        }
        finally
        {
            Directory.Delete(projectPath, recursive: true);
        }
    }

    [Test]
    public async Task EquivalentProjectPathsUseTheSameRestartLock()
    {
        string projectPath = Path.Combine(Path.GetTempPath(), $"conduit-restart-{Guid.NewGuid():N}");

        await Assert.That(ProjectRestartLock.GetLockPath(projectPath))
            .IsEqualTo(ProjectRestartLock.GetLockPath(projectPath + Path.DirectorySeparatorChar));
    }
}
