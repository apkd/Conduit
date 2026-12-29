#nullable enable

using System.Threading.Tasks;

namespace Conduit
{
    static class ReflectionTool
    {
        /// <summary>Builds the type index off the main thread.</summary>
        internal static Task PrepareAsync() => ReflectionQueryEngine.PrepareIndexAsync();

        internal static Task<BridgeCommandResult> ReflectAsync(string[] args) =>
            ReflectionQueryEngine.ReflectAsync(args);

        internal static BridgeCommandResult Reflect(string[] args) =>
            ReflectionQueryEngine.Reflect(args);
    }
}
