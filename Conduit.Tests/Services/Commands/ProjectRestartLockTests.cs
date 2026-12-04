namespace Conduit;

public sealed class ProjectRestartLockTests
{
    [Test]
    public async Task OnlyAnActiveOwnerOrItsLiveReplacementConfirmsARestart()
    {
        string projectPath = Path.Combine(Path.GetTempPath(), $"conduit-restart-{Guid.NewGuid():N}");
        try
        {
            var editor = new UnityEditorProcessRuntimeInfo(32, DateTimeOffset.UtcNow);
            var owner = Guid.NewGuid();
            using (var first = ProjectRestartLock.TryAcquire(projectPath)!)
            {
                await Assert.That(ProjectRestartLock.IsHeld(projectPath)).IsTrue();
                await Assert.That(ProjectRestartLock.TryAcquire(projectPath)).IsNull();
                first.Remember(editor, owner);
            }
            await Assert.That(ProjectRestartLock.IsHeld(projectPath)).IsFalse();
            using var next = ProjectRestartLock.TryAcquire(projectPath)!;
            await Assert.That(next.OwnerOf(editor)).IsEqualTo(owner);
            await Assert.That(next.OwnerOf(editor with { StartedAtUtc = editor.StartedAtUtc.AddDays(1) })).IsNull();
            next.Clear();
            await Assert.That(next.OwnerOf(editor)).IsNull();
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
