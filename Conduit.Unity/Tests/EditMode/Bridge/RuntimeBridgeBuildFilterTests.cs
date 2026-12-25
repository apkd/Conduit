using Conduit;
using NUnit.Framework;
using UnityEditor;

public sealed class RuntimeBridgeBuildFilterTests
{
    static readonly string[] assemblies = { "Library/Game.dll", "Library/Conduit.Unity.Runtime.dll", "Library/Conduit.Unity.Core.dll" };

    [Test]
    public void OnlyDevelopmentBuildsContainTheBridge()
    {
        var filter = new RuntimeBridgeBuildFilter();
        Assert.That(filter.OnFilterAssemblies(BuildOptions.Development | BuildOptions.AllowDebugging, assemblies), Is.EqualTo(assemblies));
        Assert.That(
            filter.OnFilterAssemblies(BuildOptions.AllowDebugging, assemblies),
            Is.EqualTo(new[] { "Library/Game.dll", "Library/Conduit.Unity.Core.dll" })
        );
    }
}
