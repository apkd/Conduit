#nullable enable

namespace Conduit
{
    sealed class BurstSourceStats
    {
        internal int InstructionCount;
        internal int LoadCount;
        internal int StoreCount;
        internal int PackedComputeCount;
        internal int BranchCount;
        internal int CallCount;

        internal string Describe()
        {
            using var pooled = ConduitPool.GetStringBuilder(out var builder);
            builder.Append(InstructionCount).Append(" instr");
            Add(LoadCount, "loads");
            Add(StoreCount, "stores");
            Add(PackedComputeCount, "packed compute");
            Add(BranchCount, "branches");
            Add(CallCount, "calls");
            return builder.ToString();

            void Add(int count, string label)
            {
                if (count > 0)
                    builder.Append(", ").Append(label).Append(' ').Append(count);
            }
        }

        internal void Add(BurstInstructionFacts facts, bool isBranch)
        {
            InstructionCount++;
            if (facts.MemoryAccess is BurstMemoryAccessKind.Load or BurstMemoryAccessKind.ReadModifyWrite)
                LoadCount++;
            if (facts.MemoryAccess is BurstMemoryAccessKind.Store or BurstMemoryAccessKind.ReadModifyWrite)
                StoreCount++;
            if (facts.SimdRole == BurstSimdRole.PackedCompute)
                PackedComputeCount++;
            if (isBranch)
                BranchCount++;
            if (facts.CallKind != BurstCallKind.None)
                CallCount++;
        }
    }
}
