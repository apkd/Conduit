#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Conduit
{
    sealed partial class BurstListing
    {
        readonly Dictionary<int, string> sourceLines = new();
        readonly Dictionary<string, List<int>> occurrences = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<BurstOptimizationRemark>> bySource = new(StringComparer.OrdinalIgnoreCase);
        int[] sourceAt = Array.Empty<int>();

        void IndexSources()
        {
            if (!IsAssembly)
                return;
            sourceAt = new int[lines.Length];
            int current = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (BurstAssemblyAnalyzer.TryReadRenderedSourceLocation(lines[i], out var source))
                {
                    current = i;
                    sourceLines.Add(i, source);
                    if (source.Length != 0)
                    {
                        if (!occurrences.TryGetValue(source, out var positions))
                            occurrences.Add(source, positions = new());
                        positions.Add(i);
                    }
                }
                sourceAt[i] = current;
            }

            foreach (var remark in Stats(main).OptimizationRemarks)
                if (remark.Source.Length > 0)
                {
                    if (!bySource.TryGetValue(remark.Source, out var list))
                        bySource.Add(remark.Source, list = new());
                    list.Add(remark);
                }
        }

        int SourceAt(Function f, int line)
            => IsAssembly && sourceAt[line] >= f.Start ? sourceAt[line] : -1;

        Function? Owner(BurstOptimizationRemark remark)
        {
            if (!symbols.TryGetValue(remark.Symbol, out var owner) || owner == null)
                return null;
            // Burst attributes some notes to a generated entry which just invokes the job.
            return owner.ForwardsToMain ? main : owner;
        }

        IEnumerable<int> Sites(string source, Function? f)
        {
            if (!occurrences.TryGetValue(source, out var positions))
                yield break;
            foreach (var i in positions)
                if (f == null || i >= f.Start && i < f.End)
                    yield return i;
        }

        static string Describe(BurstOptimizationRemark remark)
            => $"{remark.Type} {remark.Pass}{(remark.Reason.Length == 0 ? "" : "/" + remark.Reason)}: {remark.Message}";

        static bool Matches(BurstQuery query, BurstOptimizationRemark remark)
            => query.Matches(remark.Location) || query.Matches(remark.Symbol) || query.Matches(remark.Function)
               || query.Matches(Describe(remark));

        IEnumerable<string> Remarks(BurstQuery query, Function? f, bool unmappedOnly = false)
        {
            var stats = Stats(main);
            if (!unmappedOnly && stats.RemarksError.Length > 0)
                yield return "Compiler remarks unavailable: " + stats.RemarksError;
            foreach (var remark in stats.OptimizationRemarks)
            {
                var owner = Owner(remark);
                if (f != null && owner != null && owner != f || query.Find.Length > 0 && !Matches(query, remark))
                    continue;

                var sites = Sites(remark.Source, owner ?? f).Take(4).ToArray();
                if (unmappedOnly && sites.Length > 0 || f != null && owner == null && sites.Length == 0)
                    continue;
                string where;
                if (sites.Length == 0)
                    where = owner == null ? "unmapped" : Ref(owner);
                else
                {
                    var prefix = owner == null ? "possible: " : sites.Length > 1 ? "shared: " : "";
                    where = prefix + string.Join(", ", sites.Take(3).Select(i => $"{reference}@{i + 1}"));
                    if (sites.Length > 3)
                        where += ", …";
                }
                var symbol = owner == null ? remark.Function : owner.Name;
                yield return $"{where} {symbol} {remark.Location} {Describe(remark)}".Trim();
            }
        }

        static BurstLoopStats? LoopAt(BurstAsmStats stats, int line)
        {
            BurstLoopStats? inner = null;
            foreach (var loop in stats.Loops)
                if ((inner == null || loop.Depth > inner.Depth) && Array.BinarySearch(loop.Lines, line) >= 0)
                    inner = loop;
            return inner;
        }

        string LoopNote(Function function, BurstLoopStats loop)
        {
            var exits = loop.ExitLines.Length == 0 ? "" : " · exits " + string.Join(", ", loop.ExitLines.Take(4).Select(n => $"@{n + 1}"));
            return $"{Ref(function)}/L{loop.Id} · {loop.InclusiveInstructionCount} instructions · header @{loop.HeaderLine + 1}{exits}";
        }

        string Destination(Function f, int line)
        {
            if (!IsAssembly || !BurstInstructionParser.TryParseInstruction(lines[line], out var op, out var args))
                return "";

            var isCall = BurstInstructionParser.IsCall(op);
            using var pooled = ConduitPool.GetPooledList<string>(out var operands);
            BurstInstructionParser.SplitOperands(args, operands);
            if (!isCall && !BurstInstructionParser.IsConditionalBranch(op, operands)
                        && !BurstInstructionParser.IsUnconditionalBranch(op))
                return "";

            string targetName;
            if (isCall)
            {
                if (!BurstInstructionParser.IsDirectCall(op, operands))
                    return "";
                targetName = operands[0];
            }
            else if (!BurstInstructionParser.TryGetDirectBranchTarget(operands, out targetName))
                return "";
            targetName = BurstInstructionParser.CleanTransferTarget(targetName);
            if (symbols.TryGetValue(targetName, out var callee) && callee != null)
                return " → " + Ref(callee);
            if (isCall)
                return "";

            if (f.Labels == null)
            {
                f.Labels = new(StringComparer.Ordinal);
                for (int i = f.Start; i < f.End; ++i)
                    if (BurstInstructionParser.TryParseCodeLabel(lines[i], out var label))
                        f.Labels.TryAdd(label, i);
            }
            return f.Labels.TryGetValue(targetName, out var destination) ? $" → {reference}@{destination + 1}" : "";
        }
    }
}
