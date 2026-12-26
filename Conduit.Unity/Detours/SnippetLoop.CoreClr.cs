#if ENABLE_CORECLR
#nullable enable

using System.ComponentModel;
using System.Threading;

namespace Conduit
{
    /// <summary>
    /// .NET cannot stop a running loop, so the server makes each loop of a snippet call <see cref="Check"/>.
    /// It does this whenever the project has this class.
    /// </summary>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class SnippetLoop
    {
        internal static volatile ThreadAborter? Stopped;

        [Preserve]
        public static void Check()
        {
            if (Stopped is { } aborter && aborter.TryStopLoop())
                throw new ThreadInterruptedException("Thread was being aborted.");
        }
    }
}
#endif
