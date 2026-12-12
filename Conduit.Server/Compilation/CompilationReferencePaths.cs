using Microsoft.CodeAnalysis;

namespace Conduit;

readonly record struct CompilationReferencePaths(
    CompilationReferenceSet? ReferenceSet,
    bool PreserveSnippets,
    ToolExecutionResult? Failure
)
{
    internal MetadataReference[]? References => ReferenceSet?.References;
    internal string SessionInstanceId => ReferenceSet!.SessionInstanceId;

    internal static CompilationReferencePaths Failed(ToolExecutionResult failure) => new(null, false, failure);
}
