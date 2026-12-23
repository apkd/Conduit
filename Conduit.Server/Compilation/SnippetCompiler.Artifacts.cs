namespace Conduit;

public sealed partial class SnippetCompiler
{
    internal static async Task<BridgeArtifact> CreateArtifactAsync(
        string target,
        string name,
        string mediaType,
        bool preserveSnippets,
        byte[] bytes,
        CancellationToken ct)
    {
        if (PlayerSelector.TryParse(target, out _))
            return BridgeArtifact.FromBytes(name, mediaType, bytes);

        var relativePath = Path.Combine(GetSnippetDirectory(preserveSnippets), name);
        var path = Path.Combine(ProjectPathNormalizer.ToPlatformPath(target), relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, ct);
        return BridgeArtifact.FromProjectFile(name, mediaType, relativePath, bytes);
    }

    internal static async Task<SourceArtifactResult> PrepareDetourArtifactAsync(
        string target,
        string source,
        bool preserveSnippets,
        ScriptCache scripts,
        CancellationToken ct)
    {
        var snippetRoot = GetSnippetRoot(target, preserveSnippets);
        var cache = scripts.GetCompilationCache(snippetRoot);
        await cache.Gate.WaitAsync(ct);
        try
        {
            if (TryParseScriptFileName(source, out var fileName))
            {
                if (await LoadScriptAsync(cache, snippetRoot, fileName, ct) is not { } script)
                    return SourceArtifactResult.Failed(CompileError($"Detour source '{source}' was not found."));
                if (script.DetourArtifact is { } cachedArtifact)
                    return SourceArtifactResult.Succeeded(cachedArtifact);

                var artifact = new SourceArtifact(
                    ReserveArtifactId(cache, snippetRoot),
                    fileName,
                    script.Source
                );
                script.DetourArtifact = artifact;
                return SourceArtifactResult.Succeeded(artifact);
            }

            var artifactId = ReserveArtifactId(cache, snippetRoot);
            var sourceFileName = artifactId + ".cs";
            var sourceArtifact = new SourceArtifact(artifactId, sourceFileName, source);
            cache.ScriptsByName[sourceFileName] = new(source)
            {
                DetourArtifact = sourceArtifact,
            };
            if (snippetRoot is not null)
                await File.WriteAllTextAsync(Path.Combine(snippetRoot, sourceFileName), source, ct);

            return SourceArtifactResult.Succeeded(sourceArtifact);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return SourceArtifactResult.Failed(
                ToolExecutionResult.FromException(exception, string.Empty, "The detour source artifact could not be prepared.")
            );
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    static string GetSnippetDirectory(bool preserveSnippets)
        => Path.Combine(preserveSnippets ? "Library" : "Temp", "Conduit");

    static string? GetSnippetRoot(string target, bool preserveSnippets) =>
        PlayerSelector.TryParse(target, out _)
            ? null
            : Path.Combine(
                ProjectPathNormalizer.ToPlatformPath(target),
                GetSnippetDirectory(preserveSnippets)
            );

    static async Task<CachedScript?> LoadScriptAsync(
        TargetCompilationCache cache,
        string? snippetRoot,
        string fileName,
        CancellationToken ct)
    {
        // player targets do not expose project files that the server could check for edits.
        if (snippetRoot is null)
            return cache.ScriptsByName.GetValueOrDefault(fileName);

        var path = Path.Combine(snippetRoot, fileName);
        if (!File.Exists(path))
            return null;

        // timestamps can miss quick same-size rewrites, so editor cache identity follows the source text.
        var source = await File.ReadAllTextAsync(path, ct);
        if (cache.ScriptsByName.TryGetValue(fileName, out var cached))
            if (cached.Source == source)
                return cached;

        // replacing the entry invalidates execute_code and detour together.
        var script = new CachedScript(source);
        cache.ScriptsByName[fileName] = script;
        return script;
    }

    /// <summary>Takes the next free number and creates its .dll file, so that another server cannot take the same one.</summary>
    static string ReserveArtifactId(TargetCompilationCache cache, string? snippetRoot)
    {
        // each tool compiles shared sources differently, so their binary outputs need distinct names.
        string artifactId;
        do
            artifactId = (++cache.NextArtifactId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        while (snippetRoot is not null && !TryReserve(Path.Combine(snippetRoot, artifactId)));

        return artifactId;

        bool TryReserve(string path)
        {
            if (File.Exists(path + ".cs") || File.Exists(path + ".dll") || File.Exists(path + ".pdb"))
                return false;

            Directory.CreateDirectory(snippetRoot);
            try
            {
                new FileStream(path + ".dll", FileMode.CreateNew).Dispose();
                return true;
            }
            catch (IOException) when (File.Exists(path + ".dll"))
            {
                return false;
            }
        }
    }

    static int GetHighestArtifactId(string? snippetRoot)
    {
        if (snippetRoot is null || !Directory.Exists(snippetRoot))
            return 0;

        int highest = 0;
        foreach (var path in Directory.EnumerateFiles(snippetRoot))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (int.TryParse(name, out var id)
                && id > 0
                && name == id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                highest = Math.Max(highest, id);
        }

        return highest;
    }

    static bool TryParseScriptFileName(string value, out string fileName)
    {
        fileName = string.Empty;
        if (value.Length <= 3
            || !value.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || value != Path.GetFileName(value))
            return false;

        fileName = value;
        return true;
    }
}
