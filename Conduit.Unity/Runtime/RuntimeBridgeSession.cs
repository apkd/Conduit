#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit.Runtime
{
    sealed class RuntimeBridgeSession : IDisposable
    {
        readonly RuntimeDuplexConnection connection;
        readonly string endpointDirectory;
        readonly CancellationToken endpointToken;
        readonly RuntimeBridgeDispatcher dispatcher;
        readonly Dictionary<string, RuntimeBridgeDispatcher.Request> requests = new();
        bool closed;

        internal RuntimeBridgeSession(
            int id,
            RuntimeDuplexConnection connection,
            RuntimeBridgeDispatcher dispatcher,
            string endpointDirectory,
            CancellationToken endpointToken)
        {
            Id = id;
            this.connection = connection;
            this.dispatcher = dispatcher;
            this.endpointDirectory = endpointDirectory;
            this.endpointToken = endpointToken;
        }

        internal int Id { get; }

        internal async Task ReadCommandsAsync()
        {
            while (!endpointToken.IsCancellationRequested && connection.IsConnected)
            {
                var payload = await connection.Reader.ReadLineAsync();
                if (payload == null)
                    return;
                var message = BridgeProtocol.Deserialize(payload);
                if (message?.request_id is not { Length: > 0 } requestId)
                    continue;
                if (message.message_type == BridgeMessageTypes.CancelCommand)
                    Cancel(requestId);
                else if (message.message_type == BridgeMessageTypes.Command && message.command is { } command)
                    await AcceptAsync(requestId, command);
            }
        }

        internal async Task AcceptAsync(string requestId, BridgeCommand command)
        {
            var started = BridgeMessage.CreateCommandStarted(requestId);
            try
            {
                foreach (var artifact in command.artifacts)
                    artifact.ResolveInEndpoint(endpointDirectory);
            }
            catch (Exception exception)
            {
                await SendAsync(started);
                await SendAsync(BridgeMessage.CreateCommandResult(requestId, BridgeCommandResult.FromException(exception)));
                return;
            }

            RuntimeBridgeDispatcher.Request request;
            // Reserve FIFO order before a peer that sees our ACK can submit on another connection.
            lock (requests)
            {
                if (closed || requests.ContainsKey(requestId))
                    return;
                request = new(this, requestId, command);
                requests.Add(requestId, request);
                dispatcher.Enqueue(request);
            }
            await SendAsync(started);
            request.Acknowledged = true;
        }

        internal async Task CompleteAsync(RuntimeBridgeDispatcher.Request request, BridgeCommandResult result)
        {
            request.Cancellation.Dispose();
            lock (requests)
            {
                requests.Remove(request.Id);
                if (closed)
                    return;
            }
            try
            {
                // hashing and writing an image would hold up the game
                await Task.Run(() => SendAsync(BridgeMessage.CreateCommandResult(request.Id, result)));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException) { }
            catch (OperationCanceledException) when (endpointToken.IsCancellationRequested) { }
        }

        internal void Cancel(string requestId)
        {
            RuntimeBridgeDispatcher.Request? request;
            lock (requests)
                requests.TryGetValue(requestId, out request);
            if (request != null)
                dispatcher.Cancel(request);
        }

        Task SendAsync(BridgeMessage message)
        {
            if (message.result?.artifacts is { } artifacts)
            {
                try
                {
                    foreach (var artifact in artifacts)
                        if (artifact.Content != null)
                            artifact.MaterializeInEndpoint(endpointDirectory);
                        else
                            artifact.ResolveInEndpoint(endpointDirectory);
                }
                catch (Exception exception) when (
                    exception is IOException
                        or UnauthorizedAccessException
                        or InvalidOperationException
                        or ArgumentException
                        or NotSupportedException)
                {
                    message = BridgeMessage.CreateCommandResult(
                        message.request_id!,
                        BridgeCommandResult.FromException(exception)
                    );
                }
            }

            return connection.WriteAsync(
                BridgeProtocol.Serialize(message),
                endpointToken
            );
        }

        public void Dispose()
        {
            List<RuntimeBridgeDispatcher.Request> pending;
            lock (requests)
            {
                if (closed)
                    return;
                closed = true;
                if (requests.Count == 0)
                    return;
                pending = new(requests.Values);
            }
            foreach (var request in pending)
                dispatcher.Cancel(request);
        }
    }
}
