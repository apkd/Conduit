#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed partial class BurstListing
    {
        static readonly Regex spacing = new(@"[ \t]{2,}", RegexOptions.CultureInvariant);

        static string Clip(string text, int length) => text.Length <= length ? text : text[..length] + "…";

        static string Compact(string line) => spacing.Replace(line.Trim(), " ");

        // Resolving generic names can be expensive. Share the same compact text between the
        // map, code and searches, without eagerly formatting every helper in a large listing.
        string Render(int line) => rendered[line] ??= Compact(BurstSymbolFormatter.CleanLine(lines[line]));

        bool IsMatch(int line, BurstQuery query)
        {
            var text = lines[line];
            if (query.Matches(text))
                return true;
            if ((text.IndexOf('"') >= 0 || query.MatchRendered)
                && query.Matches(Render(line)))
                return true;
            if (!sourceLines.TryGetValue(line, out var source) || !bySource.TryGetValue(source, out var notes))
                return false;

            var f = FunctionAt(line);
            foreach (var note in notes)
                if (Matches(query, note) && (Owner(note) is not { } owner || owner == f))
                    return true;
            return false;
        }

        // Grow a match to its source run and nearest branch, not every instruction of a huge loop.
        (int Start, int End) Window(int line, Function? f, int start, int end)
        {
            if (f == null || !IsAssembly)
                return (Math.Max(start, line - 3), Math.Min(end, line + 5));

            start = Math.Max(start, f.Start);
            end = Math.Min(end, f.End);
            int point = line;
            if (sourceLines.ContainsKey(line) || BurstInstructionParser.TryParseCodeLabel(lines[line], out _))
                while (point + 1 < end && point < line + 8
                    && !BurstInstructionParser.TryParseInstruction(lines[point], out _, out _))
                    point++;

            var loop = LoopAt(Stats(f), point);
            if (loop != null && loop.Lines.Length <= 20 && loop.Lines[^1] - loop.Lines[0] <= 64)
                return (Math.Max(start, Math.Min(line, loop.Lines[0])), Math.Min(end, loop.Lines[^1] + 1));

            int source = SourceAt(f, point);
            int first = Math.Max(start, source < 0 ? line - 3 : Math.Min(line, Math.Max(source, line - 8)));
            int last = point;
            for (; last < end && last < point + 14; last++)
            {
                if (!BurstInstructionParser.TryParseInstruction(lines[last], out var op, out var args))
                    continue;
                using var pooled = ConduitPool.GetPooledList<string>(out var operands);
                BurstInstructionParser.SplitOperands(args, operands);
                if (BurstInstructionParser.IsConditionalBranch(op, operands)
                    || BurstInstructionParser.IsUnconditionalBranch(op) || BurstInstructionParser.IsReturn(op))
                {
                    last++;
                    break;
                }
            }
            return (first, last);
        }

        IEnumerable<int> SelectedLines(BurstQuery query, Function? function, BurstLoopStats? loop,
            int start, int end, bool range)
        {
            if (query.Find.Length == 0)
            {
                if (loop != null)
                {
                    foreach (var i in loop.Lines)
                        if (i >= start && i < end)
                            yield return i;
                }
                else
                {
                    if (!range && function == null)
                    {
                        start = main.Start;
                        end = main.End;
                    }
                    for (int i = start; i < end; i++)
                        yield return i;
                }
                yield break;
            }

            // Consume ordered matches lazily. Overlapping windows only emit their new tail.
            int printed = start;
            int lastSource = -1;
            IEnumerable<int> candidates = loop == null ? Enumerable.Range(start, end - start) : loop.Lines;
            foreach (var i in candidates)
            {
                if (i < start || i >= end)
                    continue;
                // A loop contains instructions, not their source directives. Test each attached
                // source once, without admitting hits from nearby code outside this loop.
                var source = loop == null ? -1 : SourceAt(function!, i);
                var sourceHit = source >= 0 && source != lastSource && IsMatch(source, query);
                lastSource = source;
                if (!sourceHit && !IsMatch(i, query))
                    continue;
                var (first, last) = Window(i, function ?? FunctionAt(i), start, end);
                for (int j = Math.Max(printed, first); j < last; j++)
                    if (loop == null || Array.BinarySearch(loop.Lines, j) >= 0)
                        yield return j;
                printed = Math.Max(printed, last);
            }
        }

        IEnumerable<string> Code(BurstQuery query, Function? function, BurstLoopStats? loop,
            int start, int end, bool range)
        {
            Function? active = null;
            BurstLoopStats? enclosing = null;
            var noted = new HashSet<(Function, string)>();
            int previous = -2, previousSource = -1;
            var context = "";
            foreach (int i in SelectedLines(query, function, loop, start, end, range))
            {
                var f = function ?? FunctionAt(i);
                bool gap = i != previous + 1;
                previous = i;
                if (f != active || context.Length == 0)
                {
                    active = f;
                    enclosing = null;
                    previousSource = -1;
                    context = f == null ? reference : Ref(f);
                    query.Context = "";
                    yield return $"{context} · @{i + 1}";
                }
                else if (gap && loop == null)
                {
                    previousSource = -1;
                    enclosing = null;
                    query.Context = context;
                    yield return $"… @{i + 1}";
                }

                var text = lines[i];
                if (f == null || !IsAssembly)
                {
                    query.Context = context;
                    yield return $"{i + 1} {text}";
                    continue;
                }

                var source = SourceAt(f, i);
                if (source >= 0 && source != previousSource)
                {
                    previousSource = source;
                    var site = sourceLines[source];
                    query.Context = context;
                    var counts = Stats(f).SourceAttribution.TryGetValue(site, out var metrics) && metrics.InstructionCount > 1
                        ? $" · line total: {metrics.Describe()}" : "";
                    yield return $"{source + 1} {Render(source)}{counts}";
                    if (bySource.TryGetValue(site, out var notes) && noted.Add((f, site)))
                    {
                        int shown = 0;
                        // A search for a rare compiler reason should show it even when the same
                        // line also received many unrelated notes.
                        IEnumerable<BurstOptimizationRemark> relevant = query.Find.Length == 0 || notes.Count <= 2
                            ? notes : notes.OrderByDescending(n => Matches(query, n));
                        foreach (var note in relevant)
                        {
                            if (Owner(note) is { } owner && owner != f)
                                continue;
                            if (++shown > 2)
                                continue;
                            string qualifier = Owner(note) == null ? "possible source match"
                                : occurrences[site].Count > 1 ? "shared source line" : site;
                            yield return $"Burst ({qualifier}): {Clip(Describe(note), 300)}";
                        }
                        if (shown > 2)
                            yield return $"+{shown - 2} notes · view=remarks find={site}";
                    }
                }
                if (source == i)
                    continue;

                // Hide noisy assembler metadata on ordinary reads. Explicit ranges and search
                // hits still reach these lines, as does the unmodified raw view.
                if (!range && (text.Length == 0 || text.StartsWith(".Ltmp", StringComparison.Ordinal)
                    || text.StartsWith(".", StringComparison.Ordinal) && !BurstInstructionParser.TryParseCodeLabel(text, out _))
                    && (query.Find.Length == 0 || !query.Matches(text)))
                    continue;

                var current = LoopAt(Stats(f), i);
                if (current != null && current != enclosing)
                {
                    enclosing = current;
                    yield return LoopNote(f, current);
                }
                var suffix = Destination(f, i);
                if (current != null && Array.BinarySearch(current.BackedgeLines, i) >= 0)
                    suffix += $" · L{current.Id} backedge";
                query.Context = context + (current == null ? "" : $" · L{current.Id}") +
                    (source < 0 ? "" : "\n" + Clip(Render(source), 260));
                yield return $"{i + 1} {Render(i)}{suffix}";
            }

            // Notes without a reliable code location are searchable but never pinned to a guessed instruction.
            query.Context = "";
            if (query.Find.Length != 0 && loop == null && !range)
                foreach (var note in Remarks(query, function, unmappedOnly: true))
                    yield return note;
        }
    }
}
