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
            bool wasPaused = EditorApplication.isPaused;
            var result = await CompiledSnippetRunner.ExecuteAsync(
                operation.Artifacts,
                operation.Target,
                operation.DisplayName,
                static artifact => artifact.Decode(),
                ct, operation.Timings
            );
            if (usingOldDomain)
                AddWarning("Last compilation failed; using old domain.");
            // Debug.Break and the Console's Error Pause stop frames for every later snippet.
            if (EditorApplication.isPlaying && !wasPaused && EditorApplication.isPaused)
                AddWarning($"Unity paused while this snippet ran. {EditorModeTransition.ResumeHint}");
            return result;

            void AddWarning(string warning)
                => result.diagnostic = string.IsNullOrEmpty(result.diagnostic) ? warning : warning + "\n" + result.diagnostic;
        }

        internal static bool ShouldSuppressCompilerWarning(string message)
            => message.Contains(" warning MED011:", StringComparison.Ordinal);
    }
}
