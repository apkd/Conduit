namespace Conduit;

// stdio clients own separate server processes, so restart exclusion must cross process boundaries
sealed class ProjectRestartLock(FileStream stream) : IDisposable
{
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

    // a replacement Editor can outlive the server that launched it
    internal void Remember(UnityEditorProcessRuntimeInfo editor, Guid owner)
    {
        stream.Position = 0;
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(editor.ProcessId);
        writer.Write(editor.StartedAtUtc.UtcTicks);
        writer.Write(owner.ToByteArray());
    }

    internal Guid? OwnerOf(UnityEditorProcessRuntimeInfo? editor)
    {
        if (editor is not { } current || stream.Length != sizeof(int) + sizeof(long) + 16)
            return null;
        stream.Position = 0;
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        return reader.ReadInt32() == current.ProcessId && reader.ReadInt64() == current.StartedAtUtc.UtcTicks
            ? new Guid(reader.ReadBytes(16)) : null;
    }

    internal void Clear() => stream.SetLength(0);

    // library remains stable while Unity removes and recreates Temp during startup
    internal static string GetLockPath(string projectPath)
        => Path.Combine(
            ProjectPathNormalizer.ToPlatformPath(projectPath),
            "Library",
            "ConduitRestart.lock"
        );

    public void Dispose() => stream.Dispose();
}
