#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit
{
    public sealed class McpTestTransport
    {
        readonly ConcurrentDictionary<int, TaskCompletionSource<string>> pending = new();
        readonly SemaphoreSlim writeGate = new(1, 1);
        readonly TextWriter input;
        readonly Task responses;
        int nextId;

        public McpTestTransport(TextWriter input, TextReader output, Func<string, int?> parseId, Action<string>? noise = null)
        {
            this.input = input;
            responses = ReadResponsesAsync();

            async Task ReadResponsesAsync()
            {
                while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
                    if (parseId(line) is { } id && pending.TryGetValue(id, out var reply))
                        reply.TrySetResult(line);
                    else
                        noise?.Invoke(line);
            }
        }

        public async Task<string> RequestAsync(Func<int, string> envelope, TimeSpan timeout, CancellationToken ct = default)
        {
            var id = Interlocked.Increment(ref nextId);
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.TryAdd(id, reply);
            try
            {
                await SendAsync(envelope(id)).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(timeout);
                using var registration = deadline.Token.Register(() => reply.TrySetCanceled());
                if (await Task.WhenAny(reply.Task, responses).ConfigureAwait(false) == responses)
                {
                    await responses.ConfigureAwait(false);
                    throw new EndOfStreamException($"The server exited before MCP response {id}.");
                }

                try
                {
                    return await reply.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":" + id + "}}").ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException($"Timed out waiting for MCP response {id}.");
                }
            }
            finally
            {
                pending.TryRemove(id, out _);
            }
        }

        public async Task SendAsync(string payload)
        {
            await writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await input.WriteLineAsync(payload).ConfigureAwait(false);
                await input.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }
        }
    }
}
