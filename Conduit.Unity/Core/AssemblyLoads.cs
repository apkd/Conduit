#nullable enable

using System;
using System.Reflection;
#if ENABLE_CORECLR
using System.Runtime.Loader;
#endif

namespace Conduit
{
    /// <summary>Tells caches about assemblies that load later.</summary>
    static class AssemblyLoads
    {
        internal static void Subscribe(Action<Assembly> onLoad)
        {
            AssemblyLoadEventHandler handler = (_, args) => onLoad(args.LoadedAssembly);
            AppDomain.CurrentDomain.AssemblyLoad += handler;
#if ENABLE_CORECLR
            // the event outlives a script reload. a handler that stays would keep all scripts of its time in memory.
            AssemblyLoadContext.GetLoadContext(typeof(AssemblyLoads).Assembly)!.Unloading +=
                _ => AppDomain.CurrentDomain.AssemblyLoad -= handler;
#endif
        }
    }
}
