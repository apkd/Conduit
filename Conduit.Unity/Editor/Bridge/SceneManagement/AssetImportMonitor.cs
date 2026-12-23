#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Compilation;
using UnityEditor.Rendering;
using UnityEngine;

namespace Conduit
{
    sealed class AssetImportMonitor
    {
        // imports and compiler callbacks can finish a few updates after a synchronous refresh returns
        internal const int IdleSettleUpdates = 8;
        readonly StringBuilder compilerMessageBuffer = new();
        readonly Func<BridgeCommandResult, Task> complete;
        readonly Action<int, string, string> reportCompilationErrors;
        PendingOperationState? operation;
        BridgeCommandKind commandKind;
        bool hooksInstalled;
        bool refreshReturned;
        int idleUpdateCount;

        internal AssetImportMonitor(Func<BridgeCommandResult, Task> complete, Action<int, string, string> reportCompilationErrors)
        {
            this.complete = complete;
            this.reportCompilationErrors = reportCompilationErrors;
        }

        internal void Start(PendingOperationState operation, BridgeCommandKind commandKind)
        {
            this.operation = operation;
            this.commandKind = commandKind;
            ClearCompilerMessages();

            if (TryCompletePlayModeBlock(operation.CommandType)
                || TryCompleteOpenSceneDiskChangeBlock(operation.CommandType)
                || commandKind == BridgeCommandKind.ReimportAssets && !TryPrepareReimportAssets(operation))
                return;

            InstallHooks();
            ResetSettlementState();
            if (commandKind == BridgeCommandKind.ReimportAssets)
                ReimportResolvedAssets(operation.ReimportAssetPaths);
            else
                AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);

            operation.Timings?.Split(BridgePhase.Refresh);
            refreshReturned = true;
            TryFinish(countIdleUpdate: false);
        }

        internal void ResumeRestored(PendingOperationState operation, BridgeCommandKind commandKind)
        {
            this.operation = operation;
            this.commandKind = commandKind;
            ClearCompilerMessages();
            InstallHooks();
            refreshReturned = true;
            idleUpdateCount = IdleSettleUpdates;
            TryFinish(countIdleUpdate: false);
        }

        internal void Stop()
        {
            if (hooksInstalled)
            {
                hooksInstalled = false;
                CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompilationFinished;
                if (operation?.Timings != null)
                {
                    CompilationPipeline.compilationStarted -= OnCompilationStarted;
                    CompilationPipeline.compilationFinished -= OnCompilationFinished;
                }
                EditorPump.Update -= OnUpdate;
            }

            operation = null;
            commandKind = BridgeCommandKind.Unknown;
            ResetSettlementState();
        }

        internal void ClearCompilerMessages()
            => compilerMessageBuffer.Clear();

        internal static bool ShouldBlockForPlayMode(bool isPlaying)
            => isPlaying;

        internal static string BuildPlayModeDiagnostic(string commandType = BridgeCommandTypes.RefreshAssetDatabase)
            => $"Cannot run '{commandType}' while Unity is in play mode. Use 'editmode' to return to edit mode first.";

        internal static bool ShouldWaitForIdle(bool refreshReturned, bool isCompiling, bool isUpdating, int idleUpdateCount)
            => !refreshReturned
               || isCompiling
               || isUpdating
               || idleUpdateCount < IdleSettleUpdates;

        internal static string BuildRestoredCompileErrorDiagnostic()
            => "Asset refresh completed, but the project has compilation errors.";

        internal static bool IsCompilationInputAssetPath(string assetPath, bool isManagedAssembly)
        {
            var extension = Path.GetExtension(assetPath);
            return extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                   || extension.Equals(".asmdef", StringComparison.OrdinalIgnoreCase)
                   || extension.Equals(".asmref", StringComparison.OrdinalIgnoreCase)
                   || extension.Equals(".rsp", StringComparison.OrdinalIgnoreCase)
                   || isManagedAssembly && extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
        }

        internal static string BuildCompilationInputReimportDiagnostic(string assetPath)
            => $"Cannot reimport script compilation input '{assetPath}' with '{BridgeCommandTypes.ReimportAssets}'. "
               + $"No assets were reimported. Use '{BridgeCommandTypes.RefreshAssetDatabase}' instead.";

        internal static string FormatReimportedAssetFilenames(string? assetPathPayload)
            => FormatReimportedAssetFilenames(SplitReimportAssetPaths(assetPathPayload));

        internal static string FormatReimportedAssetFilenames(IReadOnlyList<string>? assetPaths)
        {
            if (assetPaths == null || assetPaths.Count == 0)
                return "No assets were reimported.";
            if (assetPaths.Count == 1)
                return $"Reimported assets:\n- {GetAssetFileName(assetPaths[0])}";

            var collisions = new Dictionary<string, bool>(assetPaths.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var path in assetPaths)
            {
                var name = GetAssetFileName(path);
                collisions[name] = collisions.ContainsKey(name);
            }
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.Append("Reimported assets:");
            foreach (var path in assetPaths)
            {
                var name = GetAssetFileName(path);
                builder.Append("\n- ").Append(collisions[name] ? path : name);
            }
            return builder.ToString();
        }

        bool TryCompletePlayModeBlock(string commandType)
        {
            if (!ShouldBlockForPlayMode(EditorApplication.isPlaying))
                return false;

            _ = complete(
                new()
                {
                    outcome = ToolOutcome.Exception,
                    diagnostic = BuildPlayModeDiagnostic(commandType),
                }
            );
            return true;
        }

        bool TryCompleteOpenSceneDiskChangeBlock(string commandType)
        {
            if (ConduitOpenSceneDiskChangeGuard.PrepareOpenScenesForAssetRefresh(commandType) is not { Length: > 0 } diagnostic)
                return false;

            _ = complete(
                new()
                {
                    outcome = ToolOutcome.DirtyScene,
                    diagnostic = diagnostic,
                }
            );
            return true;
        }

        bool TryPrepareReimportAssets(PendingOperationState operation)
        {
            var assetPaths = ConduitSearchUtility.ResolveAssetPaths(operation.Target ?? string.Empty);
            if (assetPaths.Length == 0)
            {
                _ = complete(
                    new()
                    {
                        outcome = ToolOutcome.Success,
                        return_value = "No assets matched the query.",
                    }
                );
                return false;
            }

            // code imports can reload the domain before the bridge reports completion
            foreach (var assetPath in assetPaths)
            {
                var isManagedAssembly = Path.GetExtension(assetPath).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                                        && AssetImporter.GetAtPath(assetPath) is PluginImporter { isNativePlugin: false };
                if (!IsCompilationInputAssetPath(assetPath, isManagedAssembly))
                    continue;

                _ = complete(
                    new()
                    {
                        outcome = ToolOutcome.Exception,
                        diagnostic = BuildCompilationInputReimportDiagnostic(assetPath),
                    }
                );
                return false;
            }

            operation.ReimportAssetPaths = assetPaths;
            // resolved paths survive reloads and avoid rescanning a query against changed project state
            OperationPersistence.SaveActiveOperation(operation, BridgeCommandKind.ReimportAssets);
            return true;
        }

        void ReimportResolvedAssets(IEnumerable<string> assetPaths)
        {
            foreach (var assetPath in assetPaths)
            {
                AssetDatabase.ImportAsset(
                    assetPath,
                    ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport
                );
            }
        }

        void InstallHooks()
        {
            if (hooksInstalled)
                return;

            hooksInstalled = true;
            if (operation?.Timings != null)
            {
                CompilationPipeline.compilationStarted += OnCompilationStarted;
                CompilationPipeline.compilationFinished += OnCompilationFinished;
            }
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
            EditorPump.Update += OnUpdate;
        }

        void OnCompilationStarted(object context)
            => operation!.Timings!.compilation = System.Diagnostics.Stopwatch.GetTimestamp();

        void OnCompilationFinished(object context)
            => operation!.Timings!.Record(BridgePhase.Compilation, operation.Timings.compilation);

        void OnAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
        {
            if (AppendCompilerErrors(compilerMessageBuffer, assemblyPath, messages) is { } firstBatch
                && commandKind == BridgeCommandKind.RefreshAssetDatabase && operation is { ClientID: > 0 } current)
                reportCompilationErrors(current.ClientID, current.RequestID, firstBatch);
        }

        internal static string? AppendCompilerErrors(StringBuilder buffer, string assemblyPath, CompilerMessage[] messages)
        {
            var first = buffer.Length == 0;
            foreach (var message in messages)
            {
                if (message.type != CompilerMessageType.Error)
                    continue;

                buffer.AppendLine($"{assemblyPath}: {message.message} ({message.file}:{message.line})");
            }

            // Later assemblies still contribute to the terminal result.
            return first && buffer.Length > 0 ? buffer.ToString().TrimEnd() : null;
        }

        void OnUpdate()
        {
            try
            {
                TryFinish(countIdleUpdate: true);
            }
            catch (Exception exception)
            {
                _ = complete(BridgeCommandResult.FromException(exception));
            }
        }

        void TryFinish(bool countIdleUpdate)
        {
            if (operation == null || !BridgeCommandKinds.IsAssetImport(commandKind) || !refreshReturned)
                return;

            var isCompiling = EditorApplication.isCompiling;
            var isUpdating = EditorApplication.isUpdating;
            if (isCompiling || isUpdating)
            {
                idleUpdateCount = 0;
                return;
            }

            if (countIdleUpdate && idleUpdateCount < IdleSettleUpdates)
                idleUpdateCount++;

            if (ShouldWaitForIdle(refreshReturned, isCompiling, isUpdating, idleUpdateCount))
                return;

            operation.Timings?.Split(BridgePhase.Settlement);

            if (commandKind == BridgeCommandKind.ReimportAssets
                && GetImportFailures(operation.ReimportAssetPaths) is { } failures)
            {
                _ = complete(new() { outcome = ToolOutcome.ImportError, diagnostic = failures });
                return;
            }

            var compilerMessages = compilerMessageBuffer.Trim().ToString();
            bool hasCompilerMessages = compilerMessages.Length > 0;
            // restored refreshes miss compilation callbacks that fired before domain reload
            var hasRestoredCompileFailure = operation.IsRestored
                                            && !hasCompilerMessages
                                            && EditorUtility.scriptCompilationFailed;
            _ = complete(
                new()
                {
                    outcome = !hasCompilerMessages && !hasRestoredCompileFailure
                        ? ToolOutcome.Success
                        : ToolOutcome.CompileError,
                    return_value = commandKind == BridgeCommandKind.ReimportAssets && !hasCompilerMessages && !hasRestoredCompileFailure
                        ? FormatReimportedAssetFilenames(operation.ReimportAssetPaths)
                        : null,
                    diagnostic = !hasCompilerMessages
                        ? hasRestoredCompileFailure ? BuildRestoredCompileErrorDiagnostic() : null
                        : compilerMessages,
                }
            );
        }

        static string? GetImportFailures(IEnumerable<string> paths)
        {
            using var pooled = ConduitPool.GetPooledSet<string>(out var failures);
            foreach (var path in paths)
            {
                // the importer owns these diagnostics; unrelated console errors must not fail the request
                if (AssetImporter.GetImportLog(path) is { } log)
                    foreach (var entry in log.logEntries)
                        if ((entry.flags & ImportLogFlags.Error) != 0)
                        {
                            var prefix = $"Could not create asset from {path}: ";
                            var detail = entry.message.StartsWith(prefix, StringComparison.Ordinal)
                                ? entry.message.Substring(prefix.Length) : entry.message;
                            failures.Add($"{path}: {detail}");
                        }

                var type = AssetDatabase.GetMainAssetTypeAtPath(path);
                var messages = type == typeof(Shader)
                    ? ShaderUtil.GetShaderMessages(AssetDatabase.LoadAssetAtPath<Shader>(path))
                    : type == typeof(ComputeShader)
                        ? ShaderUtil.GetComputeShaderMessages(AssetDatabase.LoadAssetAtPath<ComputeShader>(path))
                        : null;
                if (messages != null)
                    foreach (var message in messages)
                        if (message.severity == ShaderCompilerMessageSeverity.Error)
                            failures.Add($"{path}: {message.message}");
            }
            return failures.Count == 0 ? null : string.Join("\n", failures);
        }

        void ResetSettlementState()
        {
            refreshReturned = false;
            idleUpdateCount = 0;
        }

        static string[] SplitReimportAssetPaths(string? assetPathPayload)
            => string.IsNullOrWhiteSpace(assetPathPayload)
                ? Array.Empty<string>()
                : assetPathPayload!.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);

        static string GetAssetFileName(string assetPath)
        {
            var normalizedPath = assetPath.Replace('\\', '/').TrimEnd('/');
            var separatorIndex = normalizedPath.LastIndexOf('/');
            return separatorIndex < 0 ? normalizedPath : normalizedPath[(separatorIndex + 1)..];
        }
    }
}
