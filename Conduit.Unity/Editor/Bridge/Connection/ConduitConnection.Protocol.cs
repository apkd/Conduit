#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    static partial class ConduitConnection
    {
        internal static async Task<bool> TryHandshakeAsync(
            EditorBridgeConnection connection,
            StreamReader reader,
            CancellationToken cancellationToken)
        {
            var payload = await ReadLineAsync(reader, cancellationToken);
            var message = BridgeProtocol.Deserialize(payload ?? string.Empty);
            if (message?.message_type != BridgeMessageTypes.Hello
                || message.project == null)
            {
                ConduitDiagnostics.Warn("Rejected MCP client because the first message was not a valid hello envelope.");
                return false;
            }

            var expectedProjectPath = ConduitProjectIdentity.GetProjectPath();
            var requestedProjectPath = ConduitProjectIdentity.NormalizeProjectPath(message.project.project_path);
            if (!ConduitProjectIdentity.IsSamePath(requestedProjectPath, expectedProjectPath))
            {
                ConduitDiagnostics.Warn($"Rejected MCP client for '{requestedProjectPath}' because this editor hosts '{expectedProjectPath}'.");
                return false;
            }

            var handshake = new TaskCompletionSource<BridgeProjectHandshake>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => handshake.TrySetCanceled());
            pendingHandshakes.Enqueue(handshake);
            EditorWake.Signal();
            // a blocked main thread must not make the Editor look dead, so introduce it with its last known state
            if (lastHandshake != null)
                await Task.WhenAny(handshake.Task, Task.Delay(blockedThreadDelay, cancellationToken)).ConfigureAwait(false);
            if (lastHandshake is { } known)
                handshake.TrySetResult(known);
            var project = await handshake.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            WritePayload(
                connection.Output,
                BridgeProtocol.Serialize(BridgeMessage.CreateHello(project))
            );
            if (message.protocol_version == BridgeProtocol.Version)
                return true;

            ConduitDiagnostics.Warn(
                message.protocol_version < BridgeProtocol.Version
                    ? $"Conduit server protocol {message.protocol_version} is older than Unity Editor bridge protocol {BridgeProtocol.Version}."
                    : $"Unity Editor bridge protocol {BridgeProtocol.Version} is older than Conduit server protocol {message.protocol_version}."
            );
            return false;
        }

        static async Task ReadLoopAsync(ClientSession session, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && session.Connection.IsConnected)
            {
                var payload = await ReadIncomingPayloadAsync(session, cancellationToken);
                if (payload is null)
                    break;

                var message = BridgeProtocol.Deserialize(payload);
                if (message?.request_id is { Length: > 0 }
                    && (message.message_type is BridgeMessageTypes.CancelCommand or BridgeMessageTypes.ResumeCommand
                        || message.message_type == BridgeMessageTypes.Command && message.command != null))
                {
                    if (message.command?.command_type is BridgeCommandTypes.FindHangingScript or BridgeCommandTypes.StopHangingScript)
                    {
                        _ = AnswerAboutHangingScriptAsync(session.ID, message);
                        continue;
                    }
                    if (!ConduitToolRunner.AcceptIncomingSnippet(session.ID, message))
                        continue;
                    inboundMessages.Enqueue(new(session.ID, message));
                    Interlocked.Increment(ref inboundMessageCount);
                    EditorWake.Signal();
                    _ = EnsurePickedUpAsync(session.ID, message, cancellationToken);
                    continue;
                }

                ConduitDiagnostics.Warn("Received malformed or unsupported bridge message from the MCP client.");
            }
        }

        static async Task<bool> TrySendMessageAsync(int clientId, BridgeMessage message, string? commandType)
        {
            if (!clientSessions.TryGetValue(clientId, out var session))
                return false;

            using var timeoutCts = new CancellationTokenSource(sendTimeout);
            commandType ??= ConduitToolRunner.GetActiveCommandType();
            var outboundMessage = new OutboundClientMessage(
                BridgeProtocol.Serialize(message),
                clientId,
                message.message_type,
                message.request_id,
                commandType
            );
            if (!TryQueueMessage(session, outboundMessage))
                return false;

            try
            {
                using var cancellationRegistration = timeoutCts.Token.Register(
                    static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(),
                    outboundMessage.Completion
                );
                return await outboundMessage.Completion.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ConduitDiagnostics.Warn($"Timed out while sending {outboundMessage.Context}. Closing the current pipe connection.");
                ClearConnection(session);
                return false;
            }
        }

        static async Task AnswerAboutHangingScriptAsync(int clientId, BridgeMessage message)
        {
            var command = message.command!.command_type;
            var result = command == BridgeCommandTypes.StopHangingScript
                ? await HangingScript.StopAsync().ConfigureAwait(false)
                : BridgeCommandResult.Success(HangingScript.Duration?.TotalSeconds.ToString("0"));
            await TrySendResultAsync(clientId, message.request_id!, result, command).ConfigureAwait(false);
        }

        // the main thread can stay blocked for minutes by a snippet, an import or a dialog. it cannot say so itself.
        static async Task EnsurePickedUpAsync(int clientId, BridgeMessage message, CancellationToken cancellationToken)
        {
            await Task.Delay(blockedThreadDelay, cancellationToken).ConfigureAwait(false);
            // the update that blocks can have begun shortly after the message arrived
            if (blockedThreadDelay.TotalSeconds - EditorWake.SecondsSinceUpdate is > 0 and var remaining)
                await Task.Delay(TimeSpan.FromSeconds(remaining), cancellationToken).ConfigureAwait(false);
            if (EditorWake.SecondsSinceUpdate < blockedThreadDelay.TotalSeconds)
                return;

            EditorPump.Rescue();
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (EditorWake.SecondsSinceUpdate < blockedThreadDelay.TotalSeconds
                || message.command?.command_type != BridgeCommandTypes.Status || !message.TryAnswer())
                return;

            var commands = ConduitToolRunner.RunningCommands;
            var cause = HangingScript.Duration != null ? " A script in Play Mode probably does not return. Call `playmode` with `paused=true` to stop it."
                : commands.Length > 0 ? $" It is running {commands}."
                : " It may be importing, compiling or showing a dialog.";
            await TrySendResultAsync(clientId, message.request_id!, new()
            {
                outcome = ToolOutcome.Timeout,
                diagnostic = $"Unity's main thread has been busy for {EditorWake.SecondsSinceUpdate:0} seconds.{cause}",
            }, BridgeCommandTypes.Status).ConfigureAwait(false);
        }

        static string BuildMessageContext(
            int clientId,
            string messageType,
            string? requestId,
            string? commandType)
            => $"bridge message `{messageType}` for request `{requestId ?? string.Empty}` ({commandType ?? "unknown_command"}) on pid {BridgeStatusUtility.ProcessId}, session {sessionInstanceId}, client {clientId}";
    }
}
