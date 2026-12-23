using CT = System.Threading.CancellationToken;

namespace Conduit;

public sealed partial class UnityProjectOperations
{
    internal Task<ToolExecutionResult> RunTestsAsync(
        string projectPath, string commandType, string? testFilter, bool includeTestNames, CT ct)
        => EnqueueAsync(
            projectPath,
            new()
            {
                CommandType = commandType,
                TestFilter = testFilter,
                IncludeTestNames = includeTestNames,
            },
            ct
        );
}
