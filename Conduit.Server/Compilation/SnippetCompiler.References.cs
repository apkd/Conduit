using System.Text.Json;

namespace Conduit;

public sealed partial class SnippetCompiler
{
    internal async Task<CompilationReferencePaths> GetReferencePathsAsync(
        string target,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!referenceFlights.TryGetValue(target, out var flight))
        {
            // every player run adds a process ID, so forget the players that are gone. a paused one still needs its script names.
            foreach (var key in referenceFlights.Keys)
                if (PlayerSelector.TryParse(key, out var player) && !bridgeClient.IsKnownPlayer(player))
                    referenceFlights.TryRemove(key, out _);
            flight = referenceFlights.GetOrAdd(target, static _ => new());
        }
        Task<CompilationReferencePaths> task;
        lock (flight)
        {
            if (flight.References is { } cached
                && bridgeClient.TryGetLiveHandshake(target, out var live)
                && live?.SessionInstanceId == cached.SessionInstanceId)
                return new(cached, Volatile.Read(ref live.preserve_snippets), null);

            task = FetchManifest(target, flight);
        }

        return await task.WaitAsync(ct);
    }

    /// <summary>Returns an extended reference set if Unity has loaded assemblies that <paramref name="known"/> lacks.</summary>
    internal async Task<CompilationReferenceSet?> FindNewReferencesAsync(string target, CompilationReferenceSet known, CancellationToken ct)
    {
        var flight = referenceFlights.GetOrAdd(target, static _ => new());
        Task<CompilationReferencePaths> task;
        lock (flight)
            task = FetchManifest(target, flight);

        var current = (await task.WaitAsync(ct)).ReferenceSet;
        return current != known && current?.SessionInstanceId == known.SessionInstanceId ? current : null;
    }

    Task<CompilationReferencePaths> FetchManifest(string target, ReferenceFlight flight) =>
        flight.Task is { IsCompleted: false } active
            ? active
            : flight.Task = GetReferencesCoreAsync(target, flight);

    // callers share this flight, so one caller's cancellation must not abort it
    async Task<CompilationReferencePaths> GetReferencesCoreAsync(string target, ReferenceFlight flight)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var execution = await bridgeClient.ExecuteIdempotentCommandAsync(
                target,
                BridgeIdentifiers.CreateRequestId(),
                new()
                {
                    CommandType = BridgeCommandTypes.CompilationReferences,
                    TrackUsage = false,
                },
                referenceCommandTimeout,
                CancellationToken.None
            );
            if (execution.Result?.Outcome != ToolOutcome.Success
                || string.IsNullOrWhiteSpace(execution.Result.ReturnValue))
                return CompilationReferencePaths.Failed(
                    execution.Result
                    ?? UnityProjectOperations.ToToolExecutionResult(
                        target,
                        BridgeCommandTypes.CompilationReferences,
                        execution,
                        referenceCommandTimeout
                    )
                );

            if (execution.Handshake is not { SessionInstanceId.Length: > 0 } handshake)
                return CompilationReferencePaths.Failed(
                    CompileError("Unity omitted its session identity from the compilation reference response.")
                );

            BridgeAssemblyReferenceManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(
                    execution.Result.ReturnValue,
                    ConduitJsonContext.Default.BridgeAssemblyReferenceManifest
                );
            }
            catch (JsonException exception)
            {
                return CompilationReferencePaths.Failed(
                    ToolExecutionResult.FromException(
                        exception,
                        string.Empty,
                        "Unity returned an invalid compilation reference manifest."
                    )
                );
            }

            if (manifest?.References is not { Length: > 0 } manifestReferences)
                return CompilationReferencePaths.Failed(
                    CompileError("Unity returned no usable compilation references.")
                );

            var cached = flight.References;
            if (cached?.Describes(handshake.SessionInstanceId, manifestReferences) == true)
                return new(cached, manifest.PreserveSnippets, null);

            var resolvedPaths = new Dictionary<string, string>(
                manifestReferences.Length,
                StringComparer.OrdinalIgnoreCase
            );
            var missing = new List<BridgeAssemblyReference>(manifestReferences.Length);
            foreach (var reference in manifestReferences)
            {
                var path = TryResolveAccessiblePath(reference);
                if (path is null
                    && downloadedReferences.TryGetValue(reference.Id, out var downloadedPath)
                    && HasExpectedLength(downloadedPath, reference.Length))
                {
                    path = downloadedPath;
                    MarkUsed(path);
                }

                if (path is null)
                    missing.Add(reference);
                else
                    resolvedPaths[reference.Id] = path;
            }

            if (missing.Count > 0)
            {
                var fetched = await FetchReferencesAsync(
                    target,
                    missing,
                    handshake.SessionInstanceId
                );
                if (fetched.SessionHandshake is not null)
                    continue;
                if (fetched.Failure is { } fetchFailure)
                    return CompilationReferencePaths.Failed(fetchFailure);

                foreach (var pair in fetched.Paths!)
                    resolvedPaths[pair.Key] = pair.Value;
            }

            CompilationReferenceSet references;
            lock (referenceSharingGate)
            {
                references = CompilationReferenceSet.Create(
                    handshake.SessionInstanceId,
                    manifestReferences,
                    resolvedPaths,
                    referenceFlights.Values.Select(static value => value.References),
                    // script names must stay unique within a session
                    cached?.SessionInstanceId == handshake.SessionInstanceId ? cached.Scripts : null
                );
                if (references.References.Length == 0)
                    return CompilationReferencePaths.Failed(
                        CompileError("Unity returned no valid managed compilation references.")
                    );

                // publish before another cold target builds, so it can share these snapshots.
                flight.References = references;
            }
            return new(references, manifest.PreserveSnippets, null);
        }

        return CompilationReferencePaths.Failed(
            new()
            {
                Outcome = ToolOutcome.NotConnected,
                Diagnostic = "Unity reloaded repeatedly while compilation references were being read.",
            }
        );
    }

    async Task<ReferenceFetchBatchResult> FetchReferencesAsync(
        string target,
        List<BridgeAssemblyReference> references,
        string sessionInstanceId)
    {
        var execution = await bridgeClient.ExecuteIdempotentCommandAsync(
            target,
            BridgeIdentifiers.CreateRequestId(),
            new()
            {
                CommandType = BridgeCommandTypes.AssemblyBlob,
                Args = references.Select(static reference => reference.Id).ToArray(),
                TrackUsage = false,
            },
            referenceCommandTimeout,
            CancellationToken.None
        );
        if (execution.Handshake is { } handshake
            && !string.Equals(
                handshake.SessionInstanceId,
                sessionInstanceId,
                StringComparison.Ordinal
            ))
            return ReferenceFetchBatchResult.SessionChanged(handshake);

        if (execution.Result?.Outcome != ToolOutcome.Success)
            return ReferenceFetchBatchResult.Failed(
                execution.Result
                ?? UnityProjectOperations.ToToolExecutionResult(
                    target,
                    BridgeCommandTypes.AssemblyBlob,
                    execution,
                    referenceCommandTimeout
                )
            );
        if (execution.Artifacts.Length != references.Count)
            return ReferenceFetchBatchResult.Failed(
                CompileError(
                    $"Unity returned {execution.Artifacts.Length} assembly artifacts for {references.Count} requested references."
                )
            );

        try
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "conduit",
                "player-references"
            );
            Directory.CreateDirectory(directory);
            DeleteUnusedFiles(directory);
            var paths = new Dictionary<string, string>(references.Count, StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < references.Count; index++)
            {
                var reference = references[index];
                var artifact = execution.Artifacts[index];
                if (!string.Equals(artifact.Name, reference.Id + ".dll", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Unity returned assembly artifact '{artifact.Name}' for reference '{reference.Id}'."
                    );

                var bytes = artifact.ReadVerified();
                if (reference.Length > 0 && bytes.LongLength != reference.Length)
                    throw new InvalidDataException(
                        $"Assembly '{reference.AssemblyName}' changed length during transfer."
                    );

                var path = Path.Combine(directory, artifact.Sha256 + ".dll");
                if (FileMatches(path, bytes))
                    MarkUsed(path);
                else
                    File.WriteAllBytes(path, bytes);

                downloadedReferences[reference.Id] = path;
                paths[reference.Id] = path;
            }

            return ReferenceFetchBatchResult.Succeeded(paths);

            // a server that still needs a deleted file downloads it again.
            static void DeleteUnusedFiles(string directory)
            {
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.dll"))
                    try
                    {
                        if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7))
                            file.Delete();
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }

            static bool FileMatches(string path, byte[] expected)
            {
                try
                {
                    if (new FileInfo(path) is not { Exists: true } file
                        || file.Length != expected.LongLength)
                        return false;

                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 1,
                        FileOptions.SequentialScan
                    );
                    Span<byte> buffer = stackalloc byte[16 * 1024];
                    var offset = 0;
                    while (offset < expected.Length)
                    {
                        var count = stream.Read(buffer[..Math.Min(buffer.Length, expected.Length - offset)]);
                        if (count == 0
                            || !buffer[..count].SequenceEqual(expected.AsSpan(offset, count)))
                            return false;

                        offset += count;
                    }

                    return stream.ReadByte() < 0;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }
        catch (Exception exception)
        {
            return ReferenceFetchBatchResult.Failed(
                ToolExecutionResult.FromException(
                    exception,
                    string.Empty,
                    "One or more Unity assemblies failed transfer verification."
                )
            );
        }
    }

    // files that were not used for a while get deleted
    static void MarkUsed(string path) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

    internal static string? TryResolveAccessiblePath(BridgeAssemblyReference reference)
    {
        if (string.IsNullOrWhiteSpace(reference.Path))
            return null;

        var path = reference.Path;
        if (!OperatingSystem.IsWindows())
        {
            path = path.Replace('\\', '/');
            if (path.StartsWith("Z:/", StringComparison.OrdinalIgnoreCase))
                path = '/' + path[3..];
            else if (path.Length >= 2 && path[1] == ':')
                return null;
        }

        return HasExpectedLength(path, reference.Length) ? path : null;
    }

    static bool HasExpectedLength(string path, long expectedLength)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && (expectedLength <= 0 || file.Length == expectedLength);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
