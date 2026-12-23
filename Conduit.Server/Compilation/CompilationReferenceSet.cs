using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Conduit;

// a session owns its reference set and optional detour state. Only immutable standard
// references are shared; an old set never owns the newer set or another target's detour cache.
sealed class CompilationReferenceSet
{
    static readonly ParallelOptions loadOptions = new() { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) };
    readonly HashSet<string> manifestIds;
    readonly Dictionary<ReferenceIdentity, PortableExecutableReference> reusableReferences;
    readonly Lazy<DetourSessionCache> detours;

    CompilationReferenceSet(
        string sessionInstanceId,
        HashSet<string> manifestIds,
        MetadataReference[] references,
        string[] paths,
        Dictionary<ReferenceIdentity, PortableExecutableReference> reusableReferences,
        SnippetCompiler.ScriptCache scripts)
    {
        SessionInstanceId = sessionInstanceId;
        References = references;
        Paths = paths;
        Scripts = scripts;
        this.manifestIds = manifestIds;
        this.reusableReferences = reusableReferences;
        detours = new(() => new(sessionInstanceId, references, paths));
    }

    internal string SessionInstanceId { get; }
    internal ConcurrentDictionary<string, string[]> NamespaceCandidates { get; } = new(StringComparer.Ordinal);
    internal SnippetCompiler.ScriptCache Scripts { get; }
    internal MetadataReference[] References { get; }
    internal string[] Paths { get; }
    internal DetourSessionCache GetDetourCache() => detours.Value;

    internal bool Describes(string sessionInstanceId, IEnumerable<BridgeAssemblyReference> manifest) =>
        SessionInstanceId == sessionInstanceId && manifest.All(item => manifestIds.Contains(item.Id));

    internal static CompilationReferenceSet Create(
        string sessionInstanceId,
        IReadOnlyCollection<BridgeAssemblyReference> manifest,
        IReadOnlyDictionary<string, string> resolvedPaths,
        IEnumerable<CompilationReferenceSet?> existing,
        SnippetCompiler.ScriptCache? scripts = null)
    {
        // this temporary lookup is discarded after construction. There is no process-wide
        // strong cache accumulating every historical module version.
        var available = new Dictionary<ReferenceIdentity, PortableExecutableReference>();
        foreach (var set in existing)
            if (set is not null)
                foreach (var pair in set.reusableReferences)
                    available.TryAdd(pair.Key, pair.Value);

        var entries = new (string Path, ReferenceIdentity? Identity, PortableExecutableReference? Reference)[manifest.Count];
        var missing = new List<int>();
        var count = 0;
        foreach (var item in manifest)
        {
            if (!resolvedPaths.TryGetValue(item.Id, out var path))
                continue;

            var identity = ReferenceIdentity.TryCreate(path, item.Id, item.Length);
            var shared = identity is { } key ? available.GetValueOrDefault(key) : null;
            if (shared is null)
                missing.Add(count);
            entries[count++] = (path, identity, shared);
        }

        if (missing.Count > 1)
            Parallel.ForEach(missing, loadOptions, Load);
        else if (missing.Count == 1)
            Load(missing[0]);

        // Compact successful loads in manifest order, publishing only verified snapshots.
        var references = new List<MetadataReference>(count);
        var paths = new List<string>(count);
        var reusable = new Dictionary<ReferenceIdentity, PortableExecutableReference>();
        foreach (var (path, identity, loaded) in entries.AsSpan(0, count))
        {
            if (loaded is null)
                continue;
            var reference = loaded;
            if (identity is { } key && !reusable.TryAdd(key, loaded))
                reference = reusable[key];
            references.Add(reference);
            paths.Add(path);
        }

        return new(
            sessionInstanceId,
            [.. manifest.Select(static item => item.Id)],
            references.ToArray(),
            paths.ToArray(),
            reusable,
            scripts ?? new()
        );

        void Load(int index)
        {
            ref var entry = ref entries[index];
            try
            {
                using var stream = File.OpenRead(entry.Path);
                var length = stream.Length;
                var reference = CompilationMetadata.CreateReference(stream, entry.Path);
                if (entry.Identity is { } key
                    && (length != key.Length || !HasModuleIdentity(reference, key.ModuleVersionId)))
                    entry.Identity = null;
                entry.Reference = reference;
            }
            catch (Exception exception) when (exception is BadImageFormatException or IOException)
            {
                // native and transiently unavailable images can appear in the Unity manifest.
            }
        }
    }

    static bool HasModuleIdentity(PortableExecutableReference reference, Guid expected)
    {
        var metadata = reference.GetMetadata();
        try
        {
            if (metadata is not AssemblyMetadata assembly)
                return false;
            var modules = assembly.GetModules();
            if (modules.Length != 1)
                return false;
            var reader = modules[0].GetMetadataReader();
            return reader.GetGuid(reader.GetModuleDefinition().Mvid) == expected;
        }
        finally
        {
            GC.KeepAlive(metadata);
            GC.KeepAlive(reference);
        }
    }

    readonly record struct ReferenceIdentity(string Path, Guid ModuleVersionId, long Length)
    {
        internal static ReferenceIdentity? TryCreate(string path, string id, long length)
        {
            if (length <= 0 || !Guid.TryParse(id, out var moduleVersionId) || moduleVersionId == Guid.Empty)
                return null;

            var canonicalPath = System.IO.Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
                canonicalPath = canonicalPath.ToUpperInvariant();
            return new(canonicalPath, moduleVersionId, length);
        }
    }
}
