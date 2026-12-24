#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using Conduit;
using NUnit.Framework;

public sealed partial class ConduitMcpToolsTests
{
    [TestCase("x86", "\t.text\r\n\t.intel_syntax noprefix\r\n")]
    [TestCase("armv8", "\t.text\r\n\tret\r\n")]
    [TestCase("armv9", "    .text\r\n\tret\r\n")]
    [TestCase("wasm32", "\t.text\r\n\t.file\t\"main\"\r\n")]
    [TestCase("llvmir", "; ModuleID = 'main'\r\nsource_filename = \"main\"\r\n")]
    public void BurstDump_SeparatesMultilineRemarksWithoutChangingTheRawText(string cpu, string listing)
    {
        const string remarks =
            "\r\n---------------------------\r\nRemark Type: Analysis\r\nMessage: Mention .text here\r\n" +
            "  and ; ModuleID = 'example' on a continuation\r\nPass: inline\r\nFunction: First\r\n" +
            "---------------------------\r\nRemark Type: Passed\r\nMessage: Done\r\nFunction: Second\r\n";
        var target = DumpTarget(cpu);
        var calls = new List<string>();
        var original = remarks + listing;
        var result = ViewBurstAsmTool.RequestDump("", target, options =>
        {
            calls.Add(options);
            return original;
        });

        Assert.That(calls, Has.Count.EqualTo(1));
        Assert.That(calls[0], Does.EndWith($"--debug={target.DebugLevel}\n--dump={target.Dump},IRPassAnalysis"));
        Assert.That(result.RawDump, Is.SameAs(original));
        Assert.That(result.RawListing, Is.EqualTo(listing));
        Assert.That(result.RawRemarks, Is.EqualTo(remarks));
        var stats = new BurstAsmStats();
        ViewBurstAsmTool.ReadOptimizationRemarks(result.RawRemarks, stats);
        Assert.That(stats.OptimizationRemarks, Has.Count.EqualTo(2));
        Assert.That(stats.OptimizationRemarks[1].Function, Is.EqualTo("Second"));
    }

    [TestCase("x86", "\n\t.text\n\tret")]
    [TestCase("llvmir", "; ModuleID = 'main'\n")]
    [TestCase("cil", "\n\tIL_0000: ret")]
    [TestCase("x86", "Source.cs(4,2): Burst error BC1010: unsupported call")]
    [TestCase("armv9", "Burst warning BC1234: not optimized\n\t.text\n")]
    [TestCase("x86", "Failed to compile: Invalid value `Asm` for option `target=`")]
    public void BurstDump_NoRemarksOrRealDiagnosticsNeverTriggerAnotherRequest(string cpu, string response)
    {
        var calls = new List<string>();
        var result = ViewBurstAsmTool.RequestDump("", DumpTarget(cpu), options =>
        {
            calls.Add(options);
            return response;
        });

        Assert.That(calls, Has.Count.EqualTo(1));
        if (cpu == "cil")
            Assert.That(calls[0], Does.EndWith("--dump=IL"));
        Assert.That(result.RawListing, Is.SameAs(response));
        Assert.That(result.RawDump, Is.SameAs(response));
        Assert.That(result.RawRemarks, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void BurstDump_UsesSeparateRequestsForRejectedFlagsOrUnseparableRemarks(bool rejectFlags)
    {
        const string listing = "; ModuleID = 'main'\n";
        const string remarks = "Remark Type: Analysis\nMessage: Inlined\n";
        var calls = 0;
        var result = ViewBurstAsmTool.RequestDump("", DumpTarget("llvmir"), options =>
        {
            calls++;
            if (options.EndsWith(",IRPassAnalysis", StringComparison.Ordinal))
            {
                if (rejectFlags)
                    throw new TargetInvocationException(new ArgumentException(
                        "Invalid value `IROptimized,IRPassAnalysis` for option `dump=`"
                    ));
                return remarks + "Unknown listing boundary";
            }
            return options.EndsWith("--dump=IRPassAnalysis", StringComparison.Ordinal) ? remarks : listing;
        });

        Assert.That(calls, Is.EqualTo(3));
        Assert.That(result.RawListing, Is.EqualTo(listing));
        Assert.That(result.RawRemarks, Is.EqualTo(remarks));
        Assert.That(result.RawDump, Is.EqualTo(remarks + listing));
    }

    [Test]
    public void BurstDump_IsolatedRemarksFailureDoesNotReplaceTheListing()
    {
        const string listing = "\n\t.text\n\tret";
        var result = ViewBurstAsmTool.RequestDump("", DumpTarget("x86"), options =>
            options.EndsWith(",IRPassAnalysis", StringComparison.Ordinal) ? "Remark Type: Analysis\n"
            : options.EndsWith("--dump=IRPassAnalysis", StringComparison.Ordinal)
                ? throw new NotSupportedException("Analysis unavailable")
                : listing);

        var stats = new BurstAsmStats();
        ViewBurstAsmTool.ReadOptimizationRemarks(result.RawRemarks, stats);
        Assert.That(result.RawListing, Is.EqualTo(listing));
        Assert.That(stats.OptimizationRemarks, Is.Empty);
        Assert.That(stats.RemarksError, Does.Contain("Analysis unavailable"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void BurstDump_AsksForOneResultAtATimeWhenUnityRequiresIt(bool canCompile)
    {
        const string failure = "Unable to compile method in BurstCompilerService::CompileAsync\n";
        const string listing = "\n\t.text\n\tret";
        const string remarks = "Remark Type: Analysis\nMessage: Inlined\n";
        var result = ViewBurstAsmTool.RequestDump("", DumpTarget("x86"), options =>
        {
            Assert.That(options, Does.Not.Match(@"--dump=\w+,"));
            return !canCompile ? failure : options.EndsWith("--dump=IRPassAnalysis", StringComparison.Ordinal) ? remarks : listing;
        }, canCombineDumps: false);

        Assert.That(result.RawListing, Is.EqualTo(canCompile ? listing : failure));
        Assert.That(BurstOutputFormatter.IsBurstError(result.RawListing), Is.EqualTo(!canCompile));
        Assert.That(result.RawRemarks, Is.EqualTo(canCompile ? remarks : ""));
    }

    [TestCase(
        "Game.Tools+Math, Assembly-CSharp, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null::Square(System.Single, mscorlib, Version=4.0.0.0)",
        "Square", "Game.Tools+Math", "Assembly-CSharp")]
    [TestCase(
        "Unity.Jobs.Wrapper`1[[Game.Move`1[[System.Int32, mscorlib, Version=4.0.0.0]], Game, Version=0.0.0.0]], Unity.Jobs, Version=1.0.0.0::Execute(Game.Move`1[[System.Int32, mscorlib, Version=4.0.0.0]]&, Game, Version=0.0.0.0)",
        "Execute", "Unity.Jobs.Wrapper`1[[Game.Move`1[[System.Int32, mscorlib, Version=4.0.0.0]], Game, Version=0.0.0.0]]", "Unity.Jobs")]
    public void BurstTarget_NamesAreReadFromTheMethodText(string text, string method, string declaringType, string assembly)
        => Assert.That(ViewBurstAsmTool.ParseEntryPointMethod(text), Is.EqualTo((method, declaringType, assembly)));

    static BurstOutputTarget DumpTarget(string cpu)
    {
        Assert.That(ViewBurstAsmTool.TryParseOutputTarget(cpu, out var target), Is.True);
        return target;
    }
}
