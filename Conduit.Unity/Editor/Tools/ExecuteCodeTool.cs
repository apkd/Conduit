#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace Conduit
{
    static class ExecuteCodeTool
    {
        internal static async Task<BridgeCommandResult> ExecuteAsync(PendingOperationState operation, CancellationToken ct)
        {
            bool usingOldDomain = EditorUtility.scriptCompilationFailed;
            var result = await CompiledSnippetRunner.ExecuteAsync(
                operation.Artifacts,
                operation.Target,
                operation.DisplayName,
                static artifact => artifact.Decode(),
                ct, operation.Timings
            );
            if (usingOldDomain)
            {
                const string warning = "Last compilation failed; using old domain.";
                result.diagnostic = string.IsNullOrEmpty(result.diagnostic) ? warning : warning + "\n" + result.diagnostic;
            }
            return result;
        }

        internal static bool ShouldSuppressCompilerWarning(string message)
            => message.Contains(" warning MED011:", StringComparison.Ordinal);
    }
}
