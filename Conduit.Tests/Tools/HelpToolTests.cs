namespace Conduit;

public sealed class HelpToolTests
{
    [Test]
    public async Task OfflinePlayerGetsTheSameGuideAsAnUnversionedEditor()
        => await Assert.That(HelpTool.ForTarget("player:1234")).IsEqualTo(HelpTool.ForTarget(null));

    [Test]
    public async Task ClosedProjectUsesItsOwnVersionWithoutAHandshake()
    {
        var project = Directory.CreateTempSubdirectory();
        try
        {
            await Assert.That(HelpTool.ForTarget(project.FullName)).Contains("`eid:");
            var settings = project.CreateSubdirectory("ProjectSettings");
            await File.WriteAllTextAsync(Path.Combine(settings.FullName, "ProjectVersion.txt"), "m_EditorVersion: 6000.0.0f1");
            await Assert.That(HelpTool.ForTarget(project.FullName)).Contains("`id:");
        }
        finally { project.Delete(recursive: true); }
    }
}
