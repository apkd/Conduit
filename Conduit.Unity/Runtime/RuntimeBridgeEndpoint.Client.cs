#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Debug = UnityEngine.Debug;

namespace Conduit.Runtime
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed partial class RuntimeBridgeEndpoint : IDisposable
    {
        async Task RunClientAsync(RuntimeDuplexConnection connection, CancellationToken endpointToken)
        {
            // register before the handshake so every accepted connection closes during endpoint shutdown
            using var shutdown = endpointToken.Register(connection.Dispose);
            RuntimeBridgeSession? session = null;
            try
            {
                string? payload;
                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(endpointToken))
                {
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));
                    var readTask = connection.Reader.ReadLineAsync();
                    var timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, handshakeCts.Token);
                    if (await Task.WhenAny(readTask, timeoutTask) != readTask)
                        handshakeCts.Token.ThrowIfCancellationRequested();

                    handshakeCts.Cancel();
                    payload = await readTask;
                }

                var request = BridgeProtocol.Deserialize(payload ?? string.Empty);
                if (request?.message_type != BridgeMessageTypes.Hello
                    || request.project == null
                    || request.protocol_version != BridgeProtocol.Version
                    || request.project.process_id is > 0 && request.project.process_id != descriptor.process_id
                    || request.project.session_instance_id is { Length: > 0 }
                    && request.project.session_instance_id != descriptor.session_instance_id)
                    return;

                // an accepted connection is direct proof of liveness even if the periodic lease was delayed.
                handshake.last_seen_utc = WriteDescriptor();
                await connection.WriteAsync(
                    BridgeProtocol.Serialize(BridgeMessage.CreateHello(handshake)),
                    endpointToken
                );

                session = new(
                    Interlocked.Increment(ref nextSessionId),
                    connection,
                    dispatcher,
                    endpointDirectory,
                    endpointToken
                );
                sessions[session.Id] = session;
                // A snippet can occupy Unity's thread while polling its token. Its reader must
                // still receive cancellation and disconnects without another player update.
                await Task.Run(session.ReadCommandsAsync).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!endpointToken.IsCancellationRequested) { }
            catch (OperationCanceledException) when (endpointToken.IsCancellationRequested) { }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                if (!endpointToken.IsCancellationRequested)
                    Debug.LogWarning($"Conduit player client disconnected: {exception.Message}");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                if (session != null)
                {
                    sessions.TryRemove(session.Id, out _);
                    session.Dispose();
                }
                connection.Dispose();
            }
        }
    }
}
