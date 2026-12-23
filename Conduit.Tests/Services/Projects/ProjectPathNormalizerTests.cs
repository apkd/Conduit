namespace Conduit;

public sealed class ProjectPathNormalizerTests
{
    [Test]
    [Arguments(null, "")]
    [Arguments("", "")]
    [Arguments("   ", "")]
    [Arguments("\"   \"", "")]
    [Arguments(" B:/Projects/MyGame/ ", "/mnt/b/Projects/MyGame")]
    [Arguments("\"B:\\Projects\\MyGame\\\\\"", "/mnt/b/Projects/MyGame")]
    [Arguments("'B:/Projects/MyGame/'", "/mnt/b/Projects/MyGame")]
    [Arguments(@"B:\Projects\Nested\", "/mnt/b/Projects/Nested")]
    [Arguments(@"B:\", "/mnt/b")]
    [Arguments(@"B:\mnt\b\src\BurstCanvas\", "/mnt/b/src/BurstCanvas")]
    [Arguments(@"\\wsl.localhost\Ubuntu\mnt\b\src\BurstCanvas\", "/mnt/b/src/BurstCanvas")]
    [Arguments("/mnt/b/src/BurstCanvas/", "/mnt/b/src/BurstCanvas")]
    [Arguments("/src//game/./Assets/../", "/src/game")]
    [Arguments(@"B:\Projects\.\MyGame\Assets\..", "/mnt/b/Projects/MyGame")]
    [Arguments("/src/.hidden/game..v2", "/src/.hidden/game..v2")]
    public async Task NormalizeTrimsAndCanonicalizesObviousPathDifferences(string? rawPath, string expectedPath)
        => await Assert.That(ProjectPathNormalizer.Normalize(rawPath)).IsEqualTo(expectedPath);

    [Test]
    [Arguments("")]
    [Arguments("  ")]
    [Arguments("game")]
    [Arguments("../game")]
    [Arguments("C:game")]
    [Arguments(@"\game")]
    public async Task ToolTargetsMustBeAbsolute(string path)
        => await Assert.That(() => BridgeTarget.Normalize(path)).Throws<ArgumentException>();

    [Test]
    public async Task LinksInAllPartsOfAPathAreFollowed()
    {
        if (OperatingSystem.IsWindows())
            return; // creating links needs a privilege there

        var root = Directory.CreateTempSubdirectory("conduit-links-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "real", "game")).FullName;
            Directory.CreateSymbolicLink(Path.Combine(root, "first"), Path.Combine(root, "real"));
            Directory.CreateSymbolicLink(Path.Combine(root, "second"), "first");

            await Assert.That(ProjectPathNormalizer.TryResolveLinks(Path.Combine(root, "second", "game")))
                .IsEqualTo(ProjectPathNormalizer.TryResolveLinks(project));
            await Assert.That(ProjectPathNormalizer.TryResolveLinks(project)).EndsWith("/real/game");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
