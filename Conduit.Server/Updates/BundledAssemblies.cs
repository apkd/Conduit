using System.Reflection;

namespace Conduit;

/// <summary>
/// Lets a running server continue after an update has replaced its file.
/// .NET reads each assembly of a single-file app from the app's path on first use, where the update puts another version.
/// </summary>
static class BundledAssemblies
{
    internal static void LoadAll()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<Assembly>([typeof(BundledAssemblies).Assembly]);
        while (pending.TryPop(out var assembly))
            foreach (var reference in assembly.GetReferencedAssemblies())
                if (seen.Add(reference.Name!))
                    pending.Push(Assembly.Load(reference));
    }
}
