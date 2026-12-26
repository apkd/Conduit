#nullable enable

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static partial class ConduitConnection
    {
        const int MaximumPooledPayloadBufferLength = 1024 * 1024;
        const int MaxConcurrentClients = 254;
        static readonly ConcurrentQueue<InboundClientMessage> inboundMessages = new();
        static readonly ConcurrentQueue<TaskCompletionSource<BridgeProjectHandshake>> pendingHandshakes = new();
        static readonly ConcurrentDictionary<int, ClientSession> clientSessions = new();
        static readonly UTF8Encoding utf8NoBom = new(false);
        static readonly TimeSpan sendTimeout = TimeSpan.FromSeconds(5);
        static readonly TimeSpan idleReceiveTimeout = TimeSpan.FromSeconds(BridgeContract.IdleCloseSeconds);
        static readonly TimeSpan recentAttachmentCooldown = TimeSpan.FromHours(1);
        static readonly TimeSpan blockedThreadDelay = TimeSpan.FromSeconds(2.5);
        static volatile BridgeProjectHandshake? lastHandshake;
        static readonly object gate = new();
        static CancellationTokenSource? serverLoopCts;
        static string? fifoEndpointDirectory;
        static bool started;
        static bool shuttingDown;
        static volatile bool refreshClientHandshakesRequested;
        static bool toolbarRefreshRequested;
        static volatile ConduitConnectionStatus status;
        static long attachedUntilUtcTicks;
        static int handshakeGeneration;
        static int inboundMessageCount;
        static int nextClientId;
        static readonly string sessionInstanceId = Guid.NewGuid().ToString("N");
        static readonly DateTimeOffset scriptsLoadedUtc = DateTimeOffset.UtcNow;

        internal static bool HasIncomingMessages => Volatile.Read(ref inboundMessageCount) > 0;
        internal static bool IsClientConnected(int clientId) => clientSessions.ContainsKey(clientId);

        internal static bool HasConnectedClients => !clientSessions.IsEmpty;

        internal static void EnsureStarted()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            if (started)
                return;

            started = true;
            shuttingDown = false;
            UpdateConnectionStatus(ConduitConnectionStatus.Disconnected);
            EditorPump.Update += OnEditorUpdate;
            EditorApplication.quitting += OnEditorQuitting;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            serverLoopCts = new();
            // a script can hang while Unity enters Play Mode, before the first update
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                IntroduceEditor();
            StartServer(serverLoopCts.Token);
        }

        static void IntroduceEditor()
        {
            RefreshHandshake();
            TryUpdateReloadMarker(BridgeReloadMarker.Clear);
        }

        internal static ConduitConnectionStatus GetConnectionStatus()
        {
            lock (gate)
                return GetDisplayStatus(DateTime.UtcNow.Ticks);
        }

        internal static Task<bool> TrySendCommandStartedAsync(
            int clientId,
            string requestId,
            string? commandType = null)
            => TrySendMessageAsync(
                clientId,
                BridgeMessage.CreateCommandStarted(requestId),
                commandType
            );

        internal static void ReportCompilationErrors(int clientId, string requestId, string diagnostic)
            => _ = TrySendMessageAsync(
                clientId,
                BridgeMessage.CreateCommandProgress(requestId, new() { outcome = ToolOutcome.CompileError, diagnostic = diagnostic }),
                BridgeCommandTypes.RefreshAssetDatabase
            );

        internal static Task<bool> TrySendResultAsync(
            int clientId,
            string requestId,
            BridgeCommandResult result,
            string? commandType = null)
            => TrySendMessageAsync(
                clientId,
                BridgeMessage.CreateCommandResult(requestId, result),
                commandType
            );

        static bool RegisterConnection(ClientSession session)
        {
            lock (gate)
            {
                if (shuttingDown)
                    return false;

                clientSessions[session.ID] = session;
                if (session.HandshakeGeneration != Volatile.Read(ref handshakeGeneration))
                    refreshClientHandshakesRequested = true;

                UpdateConnectionStatus(ConduitConnectionStatus.Connected);
                return true;
            }
        }

        static void ClearConnection(ClientSession session)
        {
            var removed = clientSessions.TryRemove(session.ID, out _);
            DisposeSession(session);

            if (removed)
            {
                if (clientSessions.IsEmpty)
                    UpdateConnectionStatus(ConduitConnectionStatus.Disconnected);

                if (!IsShuttingDown())
                    ConduitToolRunner.HandleClientDisconnected(session.ID);
            }
        }

        internal static void DisconnectClients()
        {
            foreach (var session in clientSessions.Values)
                ClearConnection(session);
        }

        internal static void RefreshClientHandshakes()
        {
            Interlocked.Increment(ref handshakeGeneration);
            if (!clientSessions.IsEmpty)
                PublishHandshakeChanges();
        }

        static void PublishHandshakeChanges()
        {
            // a connection registered during publication can request another pass
            refreshClientHandshakesRequested = false;
            int currentGeneration = Volatile.Read(ref handshakeGeneration);
            var hello = BridgeMessage.CreateHello(RefreshHandshake());
            foreach (var session in clientSessions.Values)
            {
                if (session.HandshakeGeneration == currentGeneration)
                    continue;

                // the same ordered writer carries preference changes and in-flight command results
                session.HandshakeGeneration = currentGeneration;
                _ = TrySendMessageAsync(session.ID, hello, null);
            }
        }

        static void OnEditorUpdate()
        {
            EditorWake.OnEditorUpdate();
            if (lastHandshake == null)
                IntroduceEditor();
#if UNITY_6000_3_OR_NEWER && MODULE_IMGUI && MODULE_UIELEMENTS
            var refreshToolbar = false;
            var attachmentDeadline = Volatile.Read(ref attachedUntilUtcTicks);
            if (Volatile.Read(ref toolbarRefreshRequested)
                || status == ConduitConnectionStatus.Disconnected
                && attachmentDeadline != 0
                && DateTime.UtcNow.Ticks >= attachmentDeadline)
            {
                lock (gate)
                {
                    if (!toolbarRefreshRequested
                        && status == ConduitConnectionStatus.Disconnected
                        && attachedUntilUtcTicks != 0
                        && DateTime.UtcNow.Ticks >= attachedUntilUtcTicks)
                    {
                        Volatile.Write(ref attachedUntilUtcTicks, 0);
                        toolbarRefreshRequested = true;
                    }

                    refreshToolbar = toolbarRefreshRequested;
                    toolbarRefreshRequested = false;
                }
            }

            if (refreshToolbar)
                ConduitToolbar.Refresh();
#endif

            // project settings and EditorPrefs must be read here, not on the transport worker
            while (pendingHandshakes.TryDequeue(out var handshake))
            {
                try
                {
                    handshake.TrySetResult(RefreshHandshake());
                }
                catch (Exception exception)
                {
                    handshake.TrySetException(exception);
                }
            }

            ReceiveInboundMessages();
            ConduitToolRunner.PumpQueuedCommands();
            if (refreshClientHandshakesRequested)
                PublishHandshakeChanges();

            ConduitEditorIdleClose.Update();
        }

        static void ReceiveInboundMessages()
        {
            if (Volatile.Read(ref inboundMessageCount) > 0)
                while (inboundMessages.TryDequeue(out var inboundMessage))
                {
                    Interlocked.Decrement(ref inboundMessageCount);
                    ConduitToolRunner.HandleIncomingCommand(
                        inboundMessage.ClientID,
                        inboundMessage.Message
                    );
                }
        }

        static void OnBeforeAssemblyReload()
        {
            TryUpdateReloadMarker(BridgeReloadMarker.Write);
            try
            {
                ReceiveInboundMessages();
                ConduitToolRunner.PrepareForAssemblyReload();
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Error("Failed to checkpoint the active MCP command before assembly reload.", exception);
            }
            finally
            {
                Stop("Assembly reload starting");
            }
        }

        static void OnEditorQuitting() => Stop("Editor quitting");

        static void TryUpdateReloadMarker(Action<string> update)
        {
            try
            {
                update(ConduitAssetPathUtility.GetProjectRootPath());
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ConduitDiagnostics.Warn($"Could not update the script reload marker: {exception.Message}");
            }
        }

        static void UpdateConnectionStatus(ConduitConnectionStatus status)
        {
            lock (gate)
            {
                var nowUtcTicks = DateTime.UtcNow.Ticks;
                var previousDisplayStatus = GetDisplayStatus(nowUtcTicks);
                ConduitConnection.status = status;
                if (status == ConduitConnectionStatus.Connected)
                    Volatile.Write(
                        ref attachedUntilUtcTicks,
                        nowUtcTicks + recentAttachmentCooldown.Ticks
                    );

                if (previousDisplayStatus != GetDisplayStatus(nowUtcTicks))
                    toolbarRefreshRequested = true;
            }
        }

        static ConduitConnectionStatus GetDisplayStatus(long nowUtcTicks)
            => status == ConduitConnectionStatus.Connected
               || nowUtcTicks < Volatile.Read(ref attachedUntilUtcTicks)
                ? ConduitConnectionStatus.Connected
                : ConduitConnectionStatus.Disconnected;

        static BridgeProjectHandshake RefreshHandshake()
            => lastHandshake = CreateHandshake(ConduitProjectIdentity.GetProjectPath());

        internal static BridgeProjectHandshake CreateHandshake(string projectPath)
        {
            return new()
            {
                project_path = projectPath,
                display_name = Path.GetFileName(projectPath),
                unity_version = Application.unityVersion,
                editor_process_id = BridgeStatusUtility.ProcessId,
                process_id = BridgeStatusUtility.ProcessId,
                endpoint_kind = "editor",
                platform = Application.platform.ToString(),
                cloud_project_id = CloudProjectSettings.projectId,
                company_name = Application.companyName,
                product_name = Application.productName,
                preserve_snippets = ConduitSnippetStorage.PreserveSnippets,
                editor_log_path = Application.consoleLogPath,
                session_instance_id = sessionInstanceId,
                LastSeenUtc = DateTimeOffset.UtcNow,
                ScriptsLoadedUtc = scriptsLoadedUtc,
            };
        }

        static bool ShouldKeepConnectionOpen(int clientId) =>
            ConduitToolRunner.HasOutstandingClientWork(clientId)
            || ConduitToolRunner.HasReconnectableWorkForAnyClient();

        static bool IsShuttingDown()
        {
            lock (gate)
                return shuttingDown;
        }

        static int CreateClientId() => Interlocked.Increment(ref nextClientId);

        static void Stop(string reason)
        {
            CancellationTokenSource? cancellationTokenSource;
            List<ClientSession>? sessions = null;

            lock (gate)
            {
                if (!started)
                    return;

                started = false;
                shuttingDown = true;
                Volatile.Write(ref attachedUntilUtcTicks, 0);
                cancellationTokenSource = serverLoopCts;
                serverLoopCts = null;

                if (!clientSessions.IsEmpty)
                {
                    sessions = new(clientSessions.Count);
                    foreach (var session in clientSessions.Values)
                        sessions.Add(session);

                    clientSessions.Clear();
                }
            }

            EditorPump.Update -= OnEditorUpdate;
            EditorApplication.quitting -= OnEditorQuitting;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            ConduitDiagnostics.Info($"{reason}; canceling Unity MCP pipe server.");
            UpdateConnectionStatus(ConduitConnectionStatus.Disconnected);

            try
            {
                cancellationTokenSource?.Cancel();
            }
            catch (Exception) { }

            if (fifoEndpointDirectory is { } endpointDirectory)
            {
                fifoEndpointDirectory = null;
                TryDeleteDirectory(endpointDirectory);
            }

            if (sessions == null)
                return;

            foreach (var session in sessions)
                DisposeSession(session);
        }

        static void DisposeSession(ClientSession session)
        {
            if (!session.TryMarkDisposed())
                return;

            try
            {
                session.WriterCancellation.Cancel();
            }
            catch (Exception) { }

            try
            {
                session.Reader.Dispose();
            }
            catch (Exception) { }

            session.Connection.Dispose();

            try
            {
                session.WriterCancellation.Dispose();
            }
            catch (Exception) { }

            try
            {
                session.OutboundSignal.Dispose();
            }
            catch (Exception) { }

            FailPendingWrites(session);
        }

    }
}
