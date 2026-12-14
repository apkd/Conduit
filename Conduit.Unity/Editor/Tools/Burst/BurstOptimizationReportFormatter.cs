#nullable enable

using System;
using System.Collections.Generic;
using System.Text;

namespace Conduit
{
    static class BurstOptimizationReportFormatter
    {
        const int MaxTopInstructions = 20;

        internal static void AppendNotes(StringBuilder builder, BurstAsmStats stats)
        {
            var movementOnly = stats.SimdPackedComputeInstructionCount == 0
                               && stats.SimdScalarComputeInstructionCount == 0
                               && stats.SimdOtherInstructionCount == 0
                               && stats.SimdTransferInstructionCount + stats.SimdLaneInstructionCount > 0;
            var fastCompilation = stats.Context.Optimization == "Fast compilation";
            if (!movementOnly && !fastCompilation)
                return;

            builder.Append("\n## Notes\n\n");
            if (movementOnly)
                builder.Append("- Vector registers are used only for transfers or lane manipulation; packed computation was not established.\n");
            if (fastCompilation)
                builder.Append("- Fast compilation limits Burst vectorization, inlining, and loop optimization.\n");
        }

        internal static void AppendMnemonicHistogram(StringBuilder builder, BurstAsmStats stats)
        {
            if (stats.InstructionCounts.Count == 0)
                return;

            using var pooledEntries = ConduitPool.GetPooledList<KeyValuePair<string, int>>(out var entries);
            foreach (var entry in stats.InstructionCounts)
                entries.Add(entry);
            entries.Sort(static (left, right) =>
            {
                var count = right.Value.CompareTo(left.Value);
                return count != 0
                    ? count
                    : string.Compare(left.Key, right.Key, StringComparison.Ordinal);
            });

            builder.Append("- Top instructions: ");
            var count = Math.Min(entries.Count, MaxTopInstructions);
            for (int index = 0; index < count; ++index)
            {
                if (index > 0)
                    builder.Append(", ");
                builder.Append(entries[index].Key)
                    .Append('=')
                    .Append(entries[index].Value);
            }
            builder.Append('\n');
        }
    }
}
