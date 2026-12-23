#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Debug = UnityEngine.Debug;

namespace Conduit.Runtime
{
    sealed partial class RuntimeBridgeEndpoint : IDisposable
    {
        async Task RunFifoAcceptLoopAsync(CancellationToken ct)
        {
            var clientsDirectory = Path.Combine(endpointDirectory, "clients");
            using var publicationWatcher = new BridgeFilePublicationWatcher(
                clientsDirectory,
                "request.json"
            );
            Func<string, Stream>? openInput = readFifoSynchronously ? path => new RuntimeWineFifoStream(path) : null;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    foreach (var clientDirectory in Directory.EnumerateDirectories(clientsDirectory))
                        if (BridgeFifoStreams.TryAccept(clientDirectory, openInput) is var (input, output))
                            _ = ServeAsync(clientDirectory, new RuntimeDuplexConnection(input, output, static () => true, readFifoSynchronously));

                    await publicationWatcher.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"Conduit player FIFO accept failed: {exception.Message}");
                    await DelayAfterFailureAsync(ct);
                }
            }

            async Task ServeAsync(string clientDirectory, RuntimeDuplexConnection connection)
            {
                await RunClientAsync(connection, ct);
                BridgeFifoStreams.Remove(clientDirectory);
            }
        }
    }
}
