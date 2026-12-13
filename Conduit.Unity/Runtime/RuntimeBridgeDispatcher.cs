#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Conduit.Runtime
{
    // Readers admit and cancel requests; only the Unity pump starts their code.
    sealed class RuntimeBridgeDispatcher
    {
        readonly LinkedList<Request> queued = new();
        readonly LinkedList<Request> probes = new();
        readonly Func<BridgeCommand, CancellationToken, Task<BridgeCommandResult>> execute;
        int running;
        bool exclusive;

        internal RuntimeBridgeDispatcher(Func<BridgeCommand, CancellationToken, Task<BridgeCommandResult>> execute)
            => this.execute = execute;

        internal void Enqueue(Request request)
        {
            lock (queued)
                (request.Kind == BridgeCommandKind.Status ? probes : queued).AddLast(request.Node);
        }

        internal void Cancel(Request request)
        {
            LinkedList<Request>? queue;
            lock (queued)
            {
                queue = request.Node.List;
                queue?.Remove(request.Node);
            }
            if (queue != null)
                _ = request.Session.CompleteAsync(request, BridgeCommandResult.RequestCancelled());
            else
                request.Cancellation.Request();
        }

        internal void Pump()
        {
            while (TakeNext() is { } request)
                _ = ExecuteAsync(request);
        }

        Request? TakeNext()
        {
            lock (queued)
            {
                for (var probe = probes.First; probe != null; probe = probe.Next)
                {
                    if (!probe.Value.Acknowledged)
                        continue;
                    probes.Remove(probe);
                    return probe.Value;
                }

                if (exclusive || queued.First is not { Value: var request } || !request.Acknowledged)
                    return null;
                var shared = BridgeCommandKinds.CanRunAlongsideSnippets(request.Kind);
                if (!shared && running != 0)
                    return null;

                queued.RemoveFirst();
                running++;
                exclusive = !shared;
                return request;
            }
        }

        async Task ExecuteAsync(Request request)
        {
            request.Command.Timings?.BeginExecution();
            var backgroundLogs = request.Command.include_background_logs ? BridgeLogs.TakeBackground() : null;
            using var logs = new BridgeLogCapture(
                scoped: request.Kind == BridgeCommandKind.Status || BridgeCommandKinds.CanRunAlongsideSnippets(request.Kind)
            );
            BridgeCommandResult result;
            try
            {
                result = request.Cancellation.IsRequested
                    ? BridgeCommandResult.RequestCancelled()
                    : await execute(request.Command, request.Cancellation.Token);
            }
            catch (OperationCanceledException) when (request.Cancellation.IsRequested)
            {
                result = BridgeCommandResult.RequestCancelled();
            }
            catch (Exception exception)
            {
                result = BridgeCommandResult.FromException(
                    BridgeExceptionFormatter.UnwrapTargetInvocationException(exception)
                );
            }

            // A closing one-command FIFO must not hold the next command behind its final write.
            if (request.Kind != BridgeCommandKind.Status)
            {
                running--;
                exclusive = false;
            }
            result.timings = request.Command.Timings?.Finish();
            result.background_logs = backgroundLogs;
            result.logs = logs.Drain();
            await request.Session.CompleteAsync(request, result);
        }

        internal sealed class Request
        {
            internal readonly RequestCancellation Cancellation = new();
            internal readonly LinkedListNode<Request> Node;
            internal readonly RuntimeBridgeSession Session;
            internal readonly string Id;
            internal readonly BridgeCommand Command;
            internal readonly BridgeCommandKind Kind;
            internal volatile bool Acknowledged;

            internal Request(RuntimeBridgeSession session, string id, BridgeCommand command)
            {
                Node = new(this);
                Session = session;
                Id = id;
                Command = command;
                Kind = BridgeCommandKinds.Parse(command.command_type);
            }
        }
    }
}
