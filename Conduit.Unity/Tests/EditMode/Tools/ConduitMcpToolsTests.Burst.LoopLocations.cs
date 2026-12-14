#nullable enable

using Conduit;
using NUnit.Framework;

public sealed partial class ConduitMcpToolsTests
{
    [Test]
    public void BurstLoopLocations_UseAbsoluteInstructionsAndIncludeNestedBodies()
    {
        var lines = new[]
        {
            "Previous:",
            "jmp rax",
            "Execute:",
            "# Example.cs:10",
            ".LBB0_0: # outer",
            "cmp eax, 0",
            "je .LBB0_3 # leave, if done",
            "\".LBB0_1\": // inner",
            "dec ebx",
            "jne short \".LBB0_1\" ; repeat",
            ".LBB0_2:",
            "dec eax",
            "jne .LBB0_0",
            ".LBB0_3: # done",
            "ret",
            "jmp rax"
        };

        var stats = BurstAssemblyAnalyzer.AnalyzeLines(lines, 3, 15, analyzeLoops: true);

        Assert.That(stats.Loops, Has.Count.EqualTo(2));
        var outer = stats.Loops[0];
        var inner = stats.Loops[1];
        Assert.That(outer.HeaderLine, Is.EqualTo(5));
        Assert.That(outer.Lines, Is.EqualTo(new[] { 5, 6, 8, 9, 11, 12 }));
        Assert.That(outer.BackedgeLines, Is.EqualTo(new[] { 12 }));
        Assert.That(outer.ExitLines, Is.EqualTo(new[] { 14 }));
        Assert.That(outer.ExitCount, Is.EqualTo(2));
        Assert.That(outer.ExclusiveInstructionCount, Is.EqualTo(4));
        Assert.That(inner.Parent, Is.SameAs(outer));
        Assert.That(inner.HeaderLine, Is.EqualTo(8));
        Assert.That(inner.Lines, Is.EqualTo(new[] { 8, 9 }));
        Assert.That(inner.BackedgeLines, Is.EqualTo(new[] { 9 }));
        Assert.That(inner.ExitLines, Is.EqualTo(new[] { 11 }));
    }

    [Test]
    public void BurstLoopLocations_SkipInterleavedExitBlocksAndOrderDistinctTargets()
    {
        var lines = new[]
        {
            ".LBB0_0:",
            "test eax, eax",
            "je .Ldone",
            "jne .Lbody",
            "ret",
            ".Lbody:",
            "dec ebx",
            "jne .LBB0_0",
            "dec ecx",
            "jne .LBB0_0",
            ".Ldone:",
            "ret"
        };

        var stats = BurstAssemblyAnalyzer.AnalyzeLines(lines, 0, lines.Length, analyzeLoops: true);

        Assert.That(stats.Loops, Has.Count.EqualTo(1));
        var loop = stats.Loops[0];
        Assert.That(loop.Lines, Is.EqualTo(new[] { 1, 2, 3, 6, 7, 8, 9 }));
        Assert.That(loop.BackedgeLines, Is.EqualTo(new[] { 7, 9 }));
        Assert.That(loop.ExitLines, Is.EqualTo(new[] { 4, 11 }));
        Assert.That(loop.ExitCount, Is.EqualTo(3));
    }

    [Test]
    public void BurstLoopLocations_QuotedLocalsStayInsideTheFunctionAndArmImmediatesSurvive()
    {
        var target = new BurstTarget("Example.Execute()", "Execute", "Example", "Example");
        var disassembly = string.Join("\n",
            "\"Example.Execute()\": # function",
            "mov w8, w0",
            "\".LBB0_1; loop #1\":",
            "subs w8, w8, #1",
            "tbnz w8, #2, \".LBB0_1; loop #1\" // continue",
            "ret");

        var stats = BurstAssemblyAnalyzer.Analyze(target, disassembly, "armv8");

        Assert.That(stats.Loops, Has.Count.EqualTo(1));
        Assert.That(stats.Loops[0].Lines, Is.EqualTo(new[] { 3, 4 }));
        Assert.That(stats.Loops[0].BackedgeLines, Is.EqualTo(new[] { 4 }));
        Assert.That(stats.Loops[0].ExitLines, Is.EqualTo(new[] { 5 }));
    }
}
