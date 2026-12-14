#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Conduit;
using NUnit.Framework;

public sealed partial class ConduitMcpToolsTests
{
    [Test]
    public void BurstBrowse_DistinguishesRepeatedMessagesAtDifferentLocations()
    {
        const string message = "loop not vectorized";
        string Remark(int line, int column) =>
            $"--- !Analysis\nRemark Type: Analysis\nPass: loop-vectorize\nFunction: Example.Execute\nMessage: /src/Move.cs:{line}:{column}: {message}\n";

        var notes = new System.Collections.Generic.List<BurstOptimizationRemark>();
        BurstCompilationParser.ParseOptimizationRemarks(Remark(2, 1) + Remark(2, 1) + Remark(2, 6) + Remark(3, 1), notes);
        Assert.That(notes.Select(n => n.Location), Is.EquivalentTo(new[] { "/src/Move.cs:2:1", "/src/Move.cs:2:6", "/src/Move.cs:3:1" }));
    }

    [Test]
    public void BurstBrowse_FollowsGeneratedEntriesAndRelatesSharedRemarksOnce()
    {
        const string entry = "8f778f1045e597de4fb57be76d58bf33";
        var listing = BurstExample("x86", string.Join("\n",
            entry + ":", "push rbp", "call \"Example.Execute()\"", "pop rbp", "ret",
            "\"Example.Execute()\":", "# Move.cs:42 while (i < n)", "inc eax", "jne .Ldone",
            "# Move.cs:42 while (i < n)", "dec ebx", ".Ldone:", "ret"),
            $"---\nRemark Type: Analysis\nPass: loop-vectorize\nFunction: {entry}\nMessage: Move.cs:42:0: possible dependence");
        var result = listing.Read("/Execute", new(new[] { "", "", "Move.cs:42" }));
        Assert.That(result, Does.Contain("inc eax").And.Contain("dec ebx"));
        Assert.That(result, Does.Contain("shared source"));
        Assert.That(Regex.Matches(result, "possible dependence"), Has.Count.EqualTo(1));
        var notes = listing.Read("", new(new[] { "", "remarks" }));
        Assert.That(notes, Does.Contain("@7").And.Contain("@10").And.Contain("Move.cs:42:0"));
    }

    [Test]
    public void BurstBrowse_ShowsTheMatchingReasonEvenWhenItIsNotTheFirstNote()
    {
        string Note(string reason) =>
            $"---\nRemark Type: Analysis\nPass: inline\nFunction: Example.Execute()\nMessage: Move.cs:42:0: {reason}\n";
        var listing = BurstExample("x86", "Example.Execute():\n# Move.cs:42\nmov eax, ebx\nret",
            Note("First") + Note("Second") + Note("Found it"));
        var result = listing.Read("", new(new[] { "", "", "Found it" }));
        Assert.That(result, Does.Contain("Found it").And.Contain("mov eax").And.Contain("view=remarks"));
    }

    [TestCase("x86")]
    [TestCase("cil")]
    [TestCase("llvmir")]
    public void BurstBrowse_AlwaysExportsTheOriginalCompilerText(string format)
    {
        var raw = "\r\n\tpreamble\r\n\t" + Guid.NewGuid().ToString("N") + "\n";
        var listing = BurstExample(format, "ret", raw: raw);
        var page = listing.Publish(new(null));
        var file = Regex.Match(page, @"Temp/Conduit/Burst/\S+").Value;
        try
        {
            Assert.That(File.ReadAllText(file), Is.EqualTo(raw));
            Assert.That(page, Does.Not.Contain("preamble"));
        }
        finally
        {
            if (file.Length > 0)
                File.Delete(file);
        }
    }

    [TestCase("cil", "// IL Method: 123\n/////\nvoid Job.Execute()\nIL_01: call Job::Foo\n// IL Method: 456\n/////\nvoid Job.Foo()\nIL_02: ret")]
    [TestCase("llvmir", "define void @Execute() {\n call void @Foo()\n}\ndefine void @Foo() {\n ret void\n}")]
    public void BurstBrowse_ScopesManagedCodeToTheRequestedFunction(string format, string code)
    {
        var listing = BurstExample(format, code);
        var body = listing.Read("/Foo", new(null));
        Assert.That(body, Does.Contain("ret").And.Not.Contain("call"));
        var caller = listing.Read("/Execute", new(new[] { "", "", "call" }));
        Assert.That(caller, Does.Contain("call").And.Not.Contain("ret"));
    }

    [Test]
    public void BurstBrowse_FindsUnmappedNotesAndUnclassifiedTextWithoutInventingCode()
    {
        var listing = BurstExample("llvmir", "preamble\n!0 = metadata",
            "---\nRemark Type: Analysis\nPass: inline\nFunction: Unknown\nMessage: a missed opportunity");
        var result = listing.Read("", new(new[] { "", "", "opportunity" }));
        Assert.That(result, Does.Contain("unmapped").And.Contain("opportunity").And.Not.Contain("metadata"));
        Assert.That(listing.Read("@1-1", new(null)), Does.Contain("preamble").And.Not.Contain("metadata"));
    }

    [Test]
    public void BurstBrowse_LargeHelpersLeadWithOrderedCallsAndLoopsBeforeTheCode()
    {
        var listing = BurstExample("x86", "Example.Execute():\ncall LongHelper\nret\nLongHelper:\ncall Prepare\n.Lloop:\n"
            + string.Concat(Enumerable.Repeat("inc eax\n", 600)) + "jne .Lloop\ncall Finish\nret");
        var page = listing.Read("/LongHelper", new(null));
        Assert.That(page, Does.Match(@"(?s)Prepare.+/L1 .+Finish.+Next:"));
        var code = listing.Read("/LongHelper", new(new[] { "", "code" }));
        Assert.That(code, Does.Contain("inc eax").And.Not.Contain("Finish"));
    }

    [Test]
    public void BurstBrowse_UnclassifiedDataOutsideTheBodyRemainsReachable()
    {
        const string data = ".text\nBefore:\nret\n.Ltmp1:\n.quad 1\n.section .rodata\n.asciz \"constant\"";
        var listing = BurstExample("armv8", data);
        Assert.That(listing.Read("@3-5", new(null)), Does.Contain(".Ltmp1").And.Contain(".quad"));
        Assert.That(listing.Read("", new(new[] { "", "", "constant" })), Does.Contain(".asciz"));
    }

    static BurstListing BurstExample(string cpu, string code, string remarks = "", string? raw = null)
    {
        Assert.That(ViewBurstAsmTool.TryParseOutputTarget(cpu, out var output), Is.True);
        var target = new BurstTarget("Example.Execute()", "Execute", "Example", Guid.NewGuid().ToString("N"));
        var context = BurstCompilationParser.ParseCompilationContext("--opt-level=3", cpu);
        return new(target, output, context, code, raw ?? code, remarks);
    }
}
