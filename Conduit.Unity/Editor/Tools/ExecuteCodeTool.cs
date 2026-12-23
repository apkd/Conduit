#nullable enable

using System;
using System.Linq;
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
            var apis = operation.Artifacts
                .Where(static artifact => artifact.name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Aggregate(SnippetApis.None, static (apis, artifact) => apis | SuspendedSnippets.FindApis(artifact.Decode()));
            if ((apis & (SnippetApis.PlayModeWait | SnippetApis.PlayModeCheck)) == SnippetApis.PlayModeWait && !EditorApplication.isPlayingOrWillChangePlaymode)
                throw new ToolInputException(
                    "Unity never completes `Awaitable.FixedUpdateAsync` in Edit Mode. "
                    + "Await `Awaitable.NextFrameAsync` instead, or enter Play Mode first."
                );

            var execution = CompiledSnippetRunner.ExecuteAsync(
                operation.Artifacts,
                operation.Target,
                operation.DisplayName,
                static artifact => artifact.Decode(),
                ct, operation.Timings
            );
            if (!execution.IsCompleted)
                SuspendedSnippets.Add(execution, apis, ct);
            BridgeCommandResult result;
            try
            {
                result = await execution;
            }
            finally
            {
                // an open progress bar covers the Editor until something clears it
                if ((apis & SnippetApis.ProgressBar) != 0 && !SuspendedSnippets.AnyUses(SnippetApis.ProgressBar))
                    EditorUtility.ClearProgressBar();
            }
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
