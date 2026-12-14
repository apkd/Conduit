#nullable enable

using System;
using System.Collections.Generic;

namespace Conduit
{
    sealed partial class BurstListing
    {
        IEnumerable<string> Overview(BurstQuery query)
        {
            var stats = Stats(main);
            var context = stats.Context;
            yield return $"{Clip(BurstSymbolFormatter.CleanDisplayName(target.DisplayName), 120)} · {output.DisplayName} · {lines.Length} lines";
            if (!context.IsEmpty && output.OutputKind != BurstOutputKind.Cil)
                yield return $"{context.CompilerTarget} · {context.Optimization} · floats {context.FloatMode}/{context.FloatPrecision} · safety {context.SafetyChecks}";
            if (IsAssembly)
            {
                var loops = !stats.LoopAnalysisCompleted ? "" : stats.Loops.Count == 1 ? " · 1 loop" : $" · {stats.Loops.Count} loops";
                yield return $"{Ref(main)} · {stats.InstructionCount} instructions{loops} · {stats.ConditionalBranchCount} conditional branches · {stats.DirectCallCount} direct, {stats.IndirectCallCount} indirect calls";
                yield return $"{stats.LoadInstructionCount} loads · {stats.StoreInstructionCount} stores · {stats.SimdPackedComputeInstructionCount} packed arithmetic · {stats.AtomicInstructionCount} atomic";
                if (stats.LoopAnalysisDiagnostic.Length > 0)
                    yield return "Loop analysis unavailable: " + stats.LoopAnalysisDiagnostic;
                foreach (var entry in functions)
                    if (entry.ForwardsToMain)
                        yield return $"Entry: {Ref(entry)} → {Ref(main)}";
            }
            if (stats.RemarksError.Length > 0)
                yield return "Remarks unavailable: " + stats.RemarksError;
            if (stats.OptimizationRemarks.Count > 0)
            {
                var note = stats.OptimizationRemarks.Find(r => Owner(r) == main);
                if (note.Message == null)
                    note = stats.OptimizationRemarks[0];
                var count = stats.OptimizationRemarks.Count;
                yield return $"{count} compiler {(count == 1 ? "note" : "notes")} · {note.Source} {Clip(note.Message, 140)}";
            }

            if (IsAssembly && stats.InstructionCount is > 0 and <= 12 && main.End - main.Start <= 48)
            {
                foreach (var line in Code(query, main, null, main.Start, main.End, false))
                    yield return line;
                query.Context = "";
            }
            else
            {
                yield return $"{Ref(main)} @{main.Start + 1}–{main.End}";
                if (IsAssembly)
                    foreach (var landmark in Landmarks(main))
                        yield return landmark;
            }

            // Prefer user functions over Burst's startup code and generated entry wrappers.
            foreach (var f in functions)
                if (f != main && !f.Display.StartsWith("burst.initialize", StringComparison.Ordinal)
                    && !f.ForwardsToMain)
                    yield return $"{Ref(f)} @{f.Start + 1}–{f.End}  {Clip(f.Display, 108)}";
        }

        IEnumerable<string> LargeFunction(Function f)
        {
            yield return $"{Ref(f)} @{f.Start + 1}–{f.End} · {Stats(f).InstructionCount} instructions · view=code to skip the map";
            foreach (var line in Landmarks(f))
                yield return line;
        }

        IEnumerable<string> Landmarks(Function f, bool detailed = false)
        {
            var stats = Stats(f);
            var loops = stats.Loops;
            int next = 0;
            for (int i = f.Start; i < f.End; ++i)
            {
                var source = SourceAt(f, i);
                if (next < loops.Count && loops[next].HeaderLine == i)
                {
                    var loop = loops[next++];
                    var detail = detailed ? BurstLoopReportFormatter.Describe(loop)
                        : $"{loop.InclusiveInstructionCount} instructions{Clue(source)}";
                    yield return $"{Ref(f)}/L{loop.Id} @{i + 1} · {detail}";
                }
                if (!BurstInstructionParser.TryParseInstruction(lines[i], out var op, out _)
                    || !BurstInstructionParser.IsCall(op))
                    continue;

                var destination = Destination(f, i);
                yield return $"{reference}@{i + 1} {Clip(Render(i), 90)}{destination}{Clue(source)}";
            }

            string Clue(int at) => at < 0 ? "" : " · " + Clip(Render(at).TrimStart('#', ';', ' '), 96);
        }

        IEnumerable<string> Details(Function f)
        {
            if (!IsAssembly)
            {
                yield return $"{Ref(f)} · {output.DisplayName} · {f.End - f.Start} lines · {Clip(f.Display, 120)}";
                yield break;
            }
            var stats = Stats(f);
            foreach (var line in BurstOutputFormatter.SplitLines(BurstReportFormatter.FormatReport(target, stats)))
                if (line.Length > 0)
                    yield return line;
            foreach (var landmark in Landmarks(f, detailed: true))
                yield return landmark;
        }
    }
}
