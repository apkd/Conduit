#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Compilation;
using UnityEditor.Experimental;
using UnityEditor.PackageManager.Requests;
using UnityEditor.Rendering;
using UnityEngine;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class AssetImportMonitor
    {
        // imports and compiler callbacks can finish a few updates after a synchronous refresh returns
        internal const int IdleSettleUpdates = 8;
        internal const string LockedReason = "a script called `EditorApplication.LockReloadAssemblies()` without `EditorApplication.UnlockReloadAssemblies()`";
        internal const string UnlockAdvice = "Call `EditorApplication.UnlockReloadAssemblies()` with `" + BridgeCommandTypes.ExecuteCode + "`, then try again.";
        const double LockedReloadSeconds = 5;
        static readonly FieldInfo? scanCounter = typeof(AssetDatabaseExperimental.AssetDatabaseCounters.ImportCounters)
            .GetField("fullScan", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        readonly StringBuilder compilerMessageBuffer = new();
        readonly Func<BridgeCommandResult, Task> complete;
        readonly Action<int, string, string> reportCompilationErrors;
        PendingOperationState? operation;
        BridgeCommandKind commandKind;
        bool hooksInstalled;
        bool refreshReturned;
        bool delayedCallsRan;
        int idleUpdateCount;
        double? lockedSince;
        ListRequest? packageResolution;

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
                || commandKind == BridgeCommandKind.ReimportAssets && !TryPrepareReimportAssets(operation))
                return;

            InstallHooks();
            ResetSettlementState();
            if (commandKind == BridgeCommandKind.RefreshAssetDatabase && PackageResolution.IsNeeded)
            {
                // Unity imports every changed asset after it resolved the packages, also those of open scenes
                if (TryImport(import: null))
                    packageResolution = PackageResolution.Start();
                return;
            }

            Import();
        }

        void OnPackagesResolved(ListRequest resolution)
        {
            if ((resolution.Error?.message ?? resolution.Result.error?.message) is { Length: > 0 } error)
            {
                Fail(ToolOutcome.ImportError, error);
                return;
            }

            PackageResolution.MarkResolved();
            Import();
        }

        void Import()
        {
            long? before = null, after = null;
            if (!TryImport(() =>
                {
                    before = CountImports();
                    if (commandKind == BridgeCommandKind.ReimportAssets)
                        ReimportResolvedAssets(operation!.ReimportAssetPaths);
                    else
                        AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                    after = CountImports();
                }))
                return;

            if (before != null && before == after)
            {
                Fail(ToolOutcome.ImportError, "Unity imported nothing, because a script called `AssetDatabase.StartAssetEditing()` without `AssetDatabase.StopAssetEditing()`. "
                                              + $"Call `AssetDatabase.StopAssetEditing()` with `{BridgeCommandTypes.ExecuteCode}`, then try again.");
                return;
            }

            operation!.Timings?.Split(BridgePhase.Refresh);
            refreshReturned = true;
            TryFinish(countIdleUpdate: false);
        }

        // a refresh scans the project unless Unity monitors its directory, and a forced import always imports.
        // neither happens while asset editing is active.
        long? CountImports()
        {
            var counters = AssetDatabaseExperimental.counters.import;
            if (commandKind == BridgeCommandKind.ReimportAssets)
                return counters.imported.total;

            return AssetDatabase.IsDirectoryMonitoringEnabled()
                ? null
                : (scanCounter?.GetValue(counters) as AssetDatabaseExperimental.AssetDatabaseCounters.Counter?)?.total;
        }

        bool TryImport(Action? import)
        {
            if (ConduitOpenSceneDiskChangeGuard.TryImport(operation!.CommandType, operation.ReimportAssetPaths, import) is not { } blocked)
                return true;

            Fail(ToolOutcome.DirtyScene, blocked);
            return false;
        }

        void Fail(string outcome, string diagnostic) => _ = complete(new() { outcome = outcome, diagnostic = diagnostic });

        internal void ResumeRestored(PendingOperationState operation, BridgeCommandKind commandKind)
        {
            this.operation = operation;
            this.commandKind = commandKind;
            ClearCompilerMessages();
            InstallHooks();
            ResetSettlementState();
            refreshReturned = true;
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
            => $"Cannot run `{commandType}` in Play Mode. Call `editmode` first.";

        internal static bool ShouldWaitForIdle(bool refreshReturned, bool isCompiling, bool isUpdating, bool delayedCallsRan, int idleUpdateCount)
            => !refreshReturned
               || isCompiling
               || isUpdating
               || !delayedCallsRan
               || idleUpdateCount < IdleSettleUpdates;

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
            => $"`{BridgeCommandTypes.ReimportAssets}` cannot reimport `{assetPath}`, because Unity compiles it. "
               + $"No assets were reimported. Call `{BridgeCommandTypes.RefreshAssetDatabase}` instead.";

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

        bool TryPrepareReimportAssets(PendingOperationState operation)
        {
            var assetPaths = ConduitSearchUtility.ResolveAssetPaths(operation.Target ?? string.Empty);
            if (assetPaths.Length == 0)
            {
                _ = complete(
                    new()
                    {
                        outcome = ToolOutcome.Exception,
                        diagnostic = $"No assets matched `{operation.Target}`.",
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
                if (packageResolution is not { } resolution)
                    TryFinish(countIdleUpdate: true);
                else if (resolution.IsCompleted)
                {
                    packageResolution = null;
                    OnPackagesResolved(resolution);
                }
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

            var isCompiling = ScriptCompilation.IsRequestedOrRunning;
            var isUpdating = EditorApplication.isUpdating;
            if (isCompiling || isUpdating)
            {
                idleUpdateCount = 0;
                delayedCallsRan = false;
                if (!isCompiling || !ScriptCompilation.IsLocked)
                    lockedSince = null;
                else if (EditorApplication.timeSinceStartup - (lockedSince ??= EditorApplication.timeSinceStartup) > LockedReloadSeconds)
                    Fail(ToolOutcome.CompileError, $"Unity cannot compile the changed scripts, because {LockedReason}. {UnlockAdvice}");
                return;
            }

            if (countIdleUpdate && !delayedCallsRan)
            {
                // the import left handlers in EditorApplication.delayCall, and one of them can start the next import
                EditorWake.RunDelayedCalls();
                delayedCallsRan = true;
            }
            else if (countIdleUpdate && idleUpdateCount < IdleSettleUpdates)
                idleUpdateCount++;

            if (ShouldWaitForIdle(refreshReturned, isCompiling, isUpdating, delayedCallsRan, idleUpdateCount))
            {
                EditorWake.Signal(); // an idle Editor would spend most of a second on these updates
                return;
            }

            operation.Timings?.Split(BridgePhase.Settlement);

            if (commandKind == BridgeCommandKind.ReimportAssets
                && GetImportFailures(operation.ReimportAssetPaths) is { } failures)
            {
                _ = complete(new() { outcome = ToolOutcome.ImportError, diagnostic = failures });
                return;
            }

            var compilerMessages = compilerMessageBuffer.Trim().ToString();
            bool hasCompilerMessages = compilerMessages.Length > 0;
            // the errors can predate this refresh, or their callbacks fired before a domain reload
            var hasEarlierErrors = commandKind == BridgeCommandKind.RefreshAssetDatabase
                                   && !hasCompilerMessages
                                   && EditorUtility.scriptCompilationFailed;
            _ = complete(
                new()
                {
                    outcome = !hasCompilerMessages && !hasEarlierErrors
                        ? ToolOutcome.Success
                        : ToolOutcome.CompileError,
                    return_value = commandKind == BridgeCommandKind.ReimportAssets && !hasCompilerMessages
                        ? FormatReimportedAssetFilenames(operation.ReimportAssetPaths)
                        : null,
                    diagnostic = !hasCompilerMessages
                        ? hasEarlierErrors ? "Asset refresh completed, but the " + BridgeContract.CompileErrorEnding : null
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
            delayedCallsRan = false;
            idleUpdateCount = 0;
            lockedSince = null;
            packageResolution = null;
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
