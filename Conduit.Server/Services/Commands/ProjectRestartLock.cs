using System.Text.Json;

namespace Conduit;

// stdio clients own separate server processes, so restart exclusion must cross process boundaries
sealed class ProjectRestartLock(FileStream stream) : IDisposable
{
    // the launcher can be a short-lived shell, not the Editor. only the launch
    // tag survives successful startup, so a later server can drain crash forks.
    readonly record struct State(
        Guid LaunchId, bool Starting, UnityEditorProcessRuntimeInfo? Process, bool OwnsLibraryMarker = false, bool ReplacementAnnounced = false);

    State state = Read(stream);

    internal Guid LaunchId => state.LaunchId;
    internal UnityEditorProcessRuntimeInfo? Launcher => state.Starting ? state.Process : null;
    internal UnityEditorProcessRuntimeInfo? PendingEditor => state.Starting ? null : state.Process;
    internal bool HasPendingStartup => state.Starting || state.Process != null;

    /// <summary>True if a reply told the caller that the next restart closes the pending Editor, which cannot finish starting.</summary>
    internal bool ReplacementAnnounced => state.ReplacementAnnounced;

    /// <summary>True if the file that Unity keeps while it creates a Library folder can only come from the last launch.</summary>
    internal bool OwnsLibraryMarker
    {
        get => state.OwnsLibraryMarker;
        set => Write(state with { OwnsLibraryMarker = value });
    }

    internal static ProjectRestartLock? TryAcquire(string projectPath)
    {
        string lockPath = GetLockPath(projectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try { return new(new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
        catch (IOException ex) when (IsSharingViolation(ex)) { return null; }
    }

    internal static bool IsHeld(string projectPath)
    {
        var path = GetLockPath(projectPath);
        if (!File.Exists(path))
            return false;
        try
        {
            using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (IOException ex) { return IsSharingViolation(ex); }
        catch (UnauthorizedAccessException) { return false; }
    }

    static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xffff) is 11 or 32;

    internal void BeginLaunch(Guid id, UnityEditorProcessRuntimeInfo? launcher) =>
        Write(state with { LaunchId = id, Starting = true, Process = launcher, ReplacementAnnounced = false });

    internal void Remember(UnityEditorProcessRuntimeInfo editor) =>
        Write(state with { Starting = false, Process = editor, ReplacementAnnounced = ReplacementAnnounced && PendingEditor == editor });

    internal void AnnounceReplacement() => Write(state with { ReplacementAnnounced = true });

    internal void Clear() => Write(state with { Starting = false, Process = null, ReplacementAnnounced = false });

    static State Read(FileStream stream)
    {
        if (stream.Length is 0 or > 1024)
            return default;
        try { return JsonSerializer.Deserialize<State>(stream); }
        catch (JsonException) { return default; } // interrupted writes and legacy binary records
    }

    void Write(State value)
    {
        if (state == value)
            return;
        stream.Position = 0;
        JsonSerializer.Serialize(stream, value);
        stream.SetLength(stream.Position);
        stream.Flush();
        state = value;
    }

    // library remains stable while Unity removes and recreates Temp during startup
    internal static string GetLockPath(string projectPath)
        => Path.Combine(
            ProjectPathNormalizer.ToPlatformPath(projectPath),
            "Library",
            "ConduitRestart.lock"
        );

    public void Dispose() => stream.Dispose();
}
