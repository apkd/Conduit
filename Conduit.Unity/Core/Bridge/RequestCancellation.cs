#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Conduit
{
    sealed class RequestCancellation : IDisposable
    {
        const int Signalling = 1, Signalled = 2, Finished = 3;
        readonly CancellationTokenSource source = new();
        int state;

        internal CancellationToken Token => source.Token;
        internal bool IsRequested => Volatile.Read(ref state) is Signalling or Signalled;

        internal void Request()
        {
            if (Interlocked.CompareExchange(ref state, Signalling, 0) != 0)
                return;

            // User callbacks may block or throw. Neither may stop the connection reader.
            _ = Task.Run(() =>
            {
                try { source.Cancel(); }
                catch (AggregateException exception) { Debug.LogException(exception); }
                finally
                {
                    if (Interlocked.CompareExchange(ref state, Signalled, Signalling) == Finished)
                        source.Dispose();
                }
            });
        }

        public void Dispose()
        {
            // The last of request completion and cancellation delivery releases the source.
            if (Interlocked.Exchange(ref state, Finished) is 0 or Signalled)
                source.Dispose();
        }
    }
}
