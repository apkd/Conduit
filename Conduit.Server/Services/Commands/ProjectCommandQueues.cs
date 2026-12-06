namespace Conduit;

sealed class ProjectCommandQueues
{
    readonly Lock gate = new();
    readonly Dictionary<string, Target> active = new(StringComparer.OrdinalIgnoreCase);

    internal Task<ToolExecutionResult> EnqueueAsync(string path, ProjectSession? editor, BridgeCommand command,
        CancellationToken ct, Func<ProjectCommandQueue> createQueue)
    {
        Target target;
        lock (gate)
        {
            if (!active.TryGetValue(path, out target!))
                active.Add(path, target = new(editor ?? new(path), createQueue()));
            target.Outstanding++;
            return target.Queue.EnqueueAsync(new(target.Session, command, ct, Release), ct);
        }

        void Release()
        {
            // A cancelled caller can detach long before Unity actually finishes the work.
            lock (gate)
                if (--target.Outstanding == 0)
                {
                    active.Remove(path);
                    target.Queue.Close();
                }
        }
    }

    sealed class Target(ProjectSession session, ProjectCommandQueue queue)
    {
        internal ProjectSession Session { get; } = session;
        internal ProjectCommandQueue Queue { get; } = queue;
        internal int Outstanding;
    }
}
