#nullable enable

namespace Conduit
{
    readonly struct BurstAnalyzedInstruction
    {
        internal readonly int Line;
        internal readonly string Mnemonic;
        internal readonly string BranchTarget;
        internal readonly string Source;
        internal readonly BurstInstructionFacts Facts;
        internal readonly bool IsConditionalBranch;
        internal readonly bool IsUnconditionalBranch;

        internal BurstAnalyzedInstruction(
            int line,
            string mnemonic,
            string branchTarget,
            string source,
            BurstInstructionFacts facts,
            bool isConditionalBranch,
            bool isUnconditionalBranch)
        {
            Line = line;
            Mnemonic = mnemonic;
            BranchTarget = branchTarget;
            Source = source;
            Facts = facts;
            IsConditionalBranch = isConditionalBranch;
            IsUnconditionalBranch = isUnconditionalBranch;
        }
    }
}
