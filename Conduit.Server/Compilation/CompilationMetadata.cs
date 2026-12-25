using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Conduit;

static class CompilationMetadata
{
    internal static PortableExecutableReference CreateReference(string path)
    {
        using var stream = File.OpenRead(path);
        return CreateReference(stream, path);
    }

    // compilation needs a stable metadata snapshot, without retaining method bodies, resources, or file locks.
    internal static PortableExecutableReference CreateReference(Stream stream, string path)
        => AssemblyMetadata.CreateFromStream(stream, PEStreamOptions.PrefetchMetadata)
            .GetReference(filePath: path);

    /// <summary>Assemblies that were downloaded from a player are stored under another file name.</summary>
    internal static string? GetAssemblyName(MetadataReference reference)
    {
        if ((reference as PortableExecutableReference)?.GetMetadata() is not AssemblyMetadata metadata)
            return null;

        var reader = metadata.GetModules()[0].GetMetadataReader();
        var name = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : null;
        GC.KeepAlive(metadata);
        return name;
    }
}
