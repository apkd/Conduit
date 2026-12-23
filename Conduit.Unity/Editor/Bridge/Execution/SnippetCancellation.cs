#nullable enable

using System;
using System.Threading;

namespace Conduit
{
    sealed class SnippetCancellation : IDisposable
    {
        readonly RequestCancellation source = new();
        int owner;

        internal SnippetCancellation(int clientId) => owner = clientId;

        internal CancellationToken Token => source.Token;
        internal bool IsRequested => source.IsRequested;
        internal bool IsOwnedBy(int clientId) => Volatile.Read(ref owner) == clientId;

        internal bool TryAttach(int clientId, Func<int, bool> isConnected)
        {
            lock (source)
            {
                if (owner == clientId)
                    return true;
                if (isConnected(owner))
                    return false;
                Volatile.Write(ref owner, clientId);
                return true;
            }
        }

        internal bool Request(int clientId)
        {
            lock (source)
            {
                if (owner != clientId)
                    return false;
                Request();
                return true;
            }
        }

        internal void Request() => source.Request();

        public void Dispose() => source.Dispose();
    }
}
