namespace Conduit;

public sealed class ProjectPathComparerTests
{
    [Test]
    public async Task ProjectsDifferingOnlyInCaseStaySeparateOnCaseSensitiveFileSystems()
        => await Assert.That(CountProjects("/src/Game", "/src/game")).IsEqualTo(OperatingSystem.IsLinux() ? 2 : 1);

    [Test]
    [Arguments("/mnt/c/Game", "/mnt/c/game")]
    [Arguments("/mnt/c/Game", "/mnt/C/Game")]
    public async Task WindowsDriveMountsIgnoreCase(string left, string right)
        => await Assert.That(CountProjects(left, right)).IsEqualTo(1);

    static int CountProjects(params string[] paths) => paths.Distinct(ProjectPathComparer.Instance).Count();
}
