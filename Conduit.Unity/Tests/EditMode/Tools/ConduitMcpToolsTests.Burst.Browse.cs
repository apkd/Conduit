#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Conduit;
using NUnit.Framework;

public sealed partial class ConduitMcpToolsTests
{
    [Test]
    public void BurstBrowse_InstructionHitsAndLineRangesRecoverTheirSourceAndRemark()
    {
        using var sample = new BurstBrowseFixture();
        var function = sample.Publish(string.Join("\n",
            "Example.Execute():",
            "# /src/Move.cs(41, 5) setup",
            "mov eax, initial_value",
            "# /src/Move.cs(42, 5) value += step;",
            ".LBB0_1: # inner loop",
            ".p2align 4",
            "inc ecx",
            "vaddps             ymm0, ymm1, ymm2",
            "jne .LBB0_1",
            "ret"),
            remarks: "--- !Analysis\nRemark Type: Analysis\nPass: loop-vectorize\n" +
                     "Function: Example.Execute()\nMessage: /src/Move.cs:42:5: possible dependence");

        var hit = BrowseBurst(function, "", "code", "vaddps ymm0");
        var range = BrowseBurst(function.Split('/')[0] + "@8-9", "", "code");
        foreach (var page in new[] { hit, range })
        {
            Assert.That(page, Does.Contain("vaddps"));
            Assert.That(page, Does.Contain("Move.cs:42"));
            Assert.That(page, Does.Contain("possible dependence"));
        }

        Assert.That(BrowseBurst(function + "/L1", "", "", "initial_value"), Does.Contain("No matches"));
        Assert.That(BrowseBurst(function + "/L1", "", "", "value += step"), Does.Contain("inc ecx"));
        var loop = BrowseBurst(function + "/L1", "", "code");
        Assert.That(loop, Does.Contain("inc ecx").And.Contain("jne").And.Not.Contain("initial_value"));
    }

    [Test]
    public void BurstBrowse_PastedCursorRetainsRegexAndLimitButNotAnObsoleteListing()
    {
        using var sample = new BurstBrowseFixture();
        var gap = string.Concat(Enumerable.Repeat("nop\n", 32));
        var function = sample.Publish("Example.Execute():\nmov eax, item_first\n" + gap
            + "mov eax, item_ignored\n" + gap + "mov eax, item_last\nret");

        var first = BrowseBurst(function, "", "code", "item_(first|last)", "true", "4");
        Assert.That(first, Does.Not.Contain("item_last"));
        var stale = NextBurst(first);
        var page = BrowseBurst(stale);
        Assert.That(BrowseBurst(stale), Is.EqualTo(page));
        var pages = new List<string> { first, page };
        while (pages.Count < 16 && !page.Contains("item_last"))
        {
            page = BrowseBurst(NextBurst(page));
            pages.Add(page);
        }
        Assert.That(string.Join("\n", pages), Does.Contain("item_first").And.Contain("item_last").And.Not.Contain("item_ignored"));

        Assert.Throws<ArgumentException>(() => BrowseBurst(function, "armv8"));
        sample.Publish("Example.Execute():\nmov eax, revised_value\nret");
        Assert.That(BrowseBurst(function, "", "code"), Does.Contain("revised_value"));
        Assert.Throws<ArgumentException>(() => BrowseBurst(stale));
    }

    [Test]
    public void BurstBrowse_DirectCallsNavigateDistinctBodiesEvenWhenShortNamesCollide()
    {
        using var sample = new BurstBrowseFixture();
        var function = sample.Publish(string.Join("\n",
            "Example.Execute():",
            "call \"A.Visit()\"",
            "call rax",
            "call External",
            "call \"B.Visit()\"",
            "call Duplicate",
            "ret",
            "\"A.Visit()\":", "mov eax, from_alpha", "ret",
            "\"B.Visit()\":", "mov eax, from_beta", "ret",
            "Duplicate:", "ret",
            "Duplicate:", "ret"));

        var calls = BrowseBurst(function, "", "code", "call");
        Assert.That(calls, Does.Contain("rax").And.Contain("External").And.Not.Contain("/Duplicate"));
        var links = Regex.Matches(calls, @"b:[0-9a-f]{12}/Visit[\w-]*")
            .Cast<Match>().Select(m => m.Value).Distinct().ToArray();
        Assert.That(links, Has.Length.EqualTo(2));
        Assert.That(BrowseBurst(links[0], "", "code"), Does.Contain("from_alpha").And.Not.Contain("from_beta"));
        Assert.That(BrowseBurst(links[1], "", "code"), Does.Contain("from_beta").And.Not.Contain("from_alpha"));
    }

    [Test]
    public void BurstBrowse_ReferenceOutlivesItsListing()
    {
        if (Type.GetType("Unity.Collections.NativeStream, Unity.Collections") == null)
            Assert.Ignore("The project has no Burst job to compile.");

        var reference = Regex.Match(View("Unity.Collections.NativeStream.ConstructJob - (IJob)"), @"b:[0-9a-f]{12}").Value;
        // newer listings push it out, like a script reload does
        for (var i = 0; i < 16; i++)
        {
            using var sample = new BurstBrowseFixture();
            sample.Publish("Example.Execute():\nret");
        }

        Assert.That(BurstListing.IsOpen(reference), Is.False);
        Assert.That(View(reference + "/Execute"), Does.Contain("NativeStream.cs"));
        Assert.That(ViewBurstAsmTool.ViewBurstAsm("b:000000000000").outcome, Is.Not.EqualTo(ToolOutcome.Success));

        static string View(string target)
        {
            var result = ViewBurstAsmTool.ViewBurstAsm(target);
            Assert.That(result.outcome, Is.EqualTo(ToolOutcome.Success), result.diagnostic);
            return result.return_value!;
        }
    }

    [Test]
    public void BurstBrowse_RawContinuationCompletesLongLinesBeforeAdvancing()
    {
        using var sample = new BurstBrowseFixture();
        var payload = new string('§', 50000);
        var function = sample.Publish("Example.Execute():\nret", raw: $"raw_start{payload}raw_end\nnext_row");
        var page = BrowseBurst(function.Split('/')[0], "", "raw", "", "false", "1");
        Assert.That(page, Does.Contain("raw_start").And.Not.Contain("raw_end"));
        var received = 0;
        while (true)
        {
            var count = page.Count(c => c == '§');
            received += count;
            if (page.Contains("raw_end"))
                break;
            Assert.That(count, Is.Positive);
            Assert.That(received, Is.LessThanOrEqualTo(payload.Length));
            page = BrowseBurst(NextBurst(page));
        }
        Assert.That(received, Is.EqualTo(payload.Length));
        Assert.That(page, Does.Not.Contain("next_row"));
        Assert.That(BrowseBurst(NextBurst(page)), Does.Contain("next_row").And.Not.Contain("raw_end"));
    }

    static string BrowseBurst(string selector, params string[] args) =>
        BurstListing.Browse(selector, new BurstQuery(args));

    static string NextBurst(string page)
    {
        var next = Regex.Match(page, @"b:[0-9a-f]{12}~[0-9a-f]+");
        Assert.That(next.Success, Is.True, page);
        return next.Value;
    }

    sealed class BurstBrowseFixture : IDisposable
    {
        readonly BurstTarget target = new("Example.Execute()", "Execute", "Example", "Browse" + Guid.NewGuid().ToString("N"));
        readonly HashSet<string> files = new();

        internal string Publish(string code, string remarks = "", string? raw = null)
        {
            var listing = new BurstListing(target, new("x86", "AVX2", "Intel"), default, code, raw ?? code, remarks);
            var page = listing.Publish(new BurstQuery(null));
            var path = Regex.Match(page, @"Temp/Conduit/Burst/[\w.-]+\.txt");
            Assert.That(path.Success, Is.True, page);
            files.Add(path.Value);
            var function = Regex.Match(page, @"b:[0-9a-f]{12}/Execute\b");
            Assert.That(function.Success, Is.True, page);
            return function.Value;
        }

        public void Dispose()
        {
            foreach (var file in files)
                File.Delete(file);
        }
    }
}
