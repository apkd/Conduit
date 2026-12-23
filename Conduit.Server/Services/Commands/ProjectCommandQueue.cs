using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace Conduit;

sealed class ProjectCommandQueue
{
    const string shutdownDiagnostic = "The MCP server is shutting down.";

    // Unity stops a snippet that ignores cancellation after two seconds, and may need a few attempts.
    static readonly TimeSpan snippetStopTime = TimeSpan.FromSeconds(5);

    readonly Channel<QueuedProjectCommand> channel;
    readonly Func<QueuedProjectCommand, CancellationToken, Task<ToolExecutionResult>> executor;
    readonly CancellationToken shutdownToken;
    readonly ILogger<ProjectCommandQueue> logger;
#if DEBUG
    int queuedDepth;
    int lastLoggedQueueDepth;
#endif

    public ProjectCommandQueue(
        ILogger<ProjectCommandQueue> logger,
        Func<QueuedProjectCommand, CancellationToken, Task<ToolExecutionResult>> executor,
        CancellationToken shutdownToken
    )
    {
        this.logger = logger;
        this.executor = executor;
        this.shutdownToken = shutdownToken;
        channel = Channel.CreateUnbounded<QueuedProjectCommand>(
            new()
            {
                SingleReader = true,
                SingleWriter = false,
            }
        );

        Completion = ProcessAsync();
    }

    // shutdown settles requests without waiting for uncooperative executor work to finish.
    internal Task Completion { get; }
    internal void Close() => channel.Writer.TryComplete();

    public async Task<ToolExecutionResult> EnqueueAsync(QueuedProjectCommand command, CancellationToken ct)
    {
        command.Session.IncrementQueuedCount();
#if DEBUG
        LogQueueDepthIfNeeded(Interlocked.Increment(ref queuedDepth), command.Session.ProjectPath);
#endif

        if (ct.IsCancellationRequested || shutdownToken.IsCancellationRequested || !channel.Writer.TryWrite(command))
        {
            DecrementQueuedCount(command);
            var result = ToolExecutionResult.Cancelled(
                ct.IsCancellationRequested
                    ? "The request was cancelled before it entered the Unity queue."
                    : shutdownDiagnostic
            );
            command.SetResult(result);
            return result;
        }

        if (!ct.CanBeCanceled)
            return await command.Completion.Task;

        try
        {
            return await command.Completion.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var commandKind = BridgeCommandKinds.Parse(command.Command.CommandType);
            if (command.Started is { Task.IsCompleted: true }
                && await Task.WhenAny(command.Completion.Task, Task.Delay(snippetStopTime, shutdownToken)) == command.Completion.Task)
                return await command.Completion.Task;

            if (BridgeCommandKinds.SupportsCancellation(commandKind))
            {
                var diagnostic = commandKind switch
                {
                    BridgeCommandKind.ExecuteCode => "The request was cancelled. A running snippet may continue until it observes cancellation.",
                    BridgeCommandKind.DiscardScenes => "Discard cancellation requested. Unity may still reload the scene. Check 'status' before retrying.",
                    _ => "The request was cancelled. Unity is stopping the test run.",
                };
                logger.ZLogWarning(
                    $"Queued cancellable Unity command '{command.Command.CommandType}' for project {command.Session.ProjectPath} was cancelled by the caller."
                );
                return ToolExecutionResult.Cancelled(diagnostic);
            }

            logger.ZLogWarning(
                $"Queued Unity command '{command.Command.CommandType}' for project {command.Session.ProjectPath} was cancelled by the caller while Unity work kept running."
            );

            return ToolExecutionResult.Cancelled("The request was cancelled while Unity work kept running.");
        }
    }

    async Task ProcessAsync()
    {
        List<Task> snippets = [];
        try
        {
            await foreach (var command in channel.Reader.ReadAllAsync(shutdownToken))
            {
                if (snippets.Count > 0
                    && !BridgeCommandKinds.CanRunAlongsideSnippets(BridgeCommandKinds.Parse(command.Command.CommandType)))
                {
                    try
                    {
                        foreach (var snippet in snippets)
                            await snippet.WaitAsync(command.RequestCancellation);
                        snippets.Clear();
                    }
                    catch (OperationCanceledException) when (command.RequestCancellation.IsCancellationRequested) { }
                }
                if (shutdownToken.IsCancellationRequested)
                {
                    DecrementQueuedCount(command);
                    command.SetResult(ToolExecutionResult.Cancelled(shutdownDiagnostic));
                    break;
                }

                command.BeginDispatch(); // disarm a queue-only deadline before checking which side won
                if (command.RequestCancellation.IsCancellationRequested)
                {
                    DecrementQueuedCount(command);
                    command.SetResult(ToolExecutionResult.Cancelled("The request was cancelled before Unity work started."));
                    continue;
                }

                var execution = RunAsync(command);
                DecrementQueuedCount(command);
                if (command.Started is { } admission)
                {
                    snippets.RemoveAll(static task => task.IsCompleted);
                    snippets.Add(execution);
                    // Connection setup and compilation can suspend before Unity actually admits the snippet.
                    await Task.WhenAny(admission.Task, execution);
                }
                else
                    await execution;
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { }
        finally
        {
            // close admission before draining so a racing producer cannot strand a command.
            channel.Writer.TryComplete();
            while (channel.Reader.TryRead(out var command))
            {
                DecrementQueuedCount(command);
                command.SetResult(ToolExecutionResult.Cancelled(shutdownDiagnostic));
            }
            await Task.WhenAll(snippets);
        }

        async Task RunAsync(QueuedProjectCommand command)
        {
            try
            {
                command.SetResult(await ExecuteAsync(command).WaitAsync(shutdownToken));
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                command.SetResult(ToolExecutionResult.Cancelled(shutdownDiagnostic));
            }
        }

        async Task<ToolExecutionResult> ExecuteAsync(QueuedProjectCommand command)
        {
            // observe failures even if shutdown has already ended the queue's wait.
            try
            {
                return await executor(command, shutdownToken);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                return ToolExecutionResult.Cancelled(shutdownDiagnostic);
            }
            catch (OperationCanceledException) when (command.RequestCancellation.IsCancellationRequested)
            {
                return ToolExecutionResult.Cancelled("The request was cancelled before Unity work started.");
            }
            catch (Exception exception)
            {
                logger.ZLogError(exception, $"Queued Unity command failed for project {command.Session.ProjectPath}.");
                return ToolExecutionResult.FromException(
                    exception,
                    string.Empty,
                    "The MCP server failed while processing the queued Unity command."
                );
            }
        }
    }

    void DecrementQueuedCount(QueuedProjectCommand command)
    {
        command.Session.DecrementQueuedCount();
#if DEBUG
        Interlocked.Decrement(ref queuedDepth);
#endif
    }

#if DEBUG
    void LogQueueDepthIfNeeded(int depth, string projectPath)
    {
        const int warningThreshold = 8;
        if (depth < warningThreshold)
            return;

        if (depth <= Volatile.Read(ref lastLoggedQueueDepth))
            return;

        Volatile.Write(ref lastLoggedQueueDepth, depth);
        logger.ZLogDebug($"Unity command queue depth reached {depth} for project {projectPath}.");
    }
#endif
}
