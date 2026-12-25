#if !ENABLE_CORECLR
#nullable enable

using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

namespace Conduit
{
    /// <summary>
    /// Lets other threads stop code that keeps the current thread busy, with a ThreadAbortException.
    /// If the exception cannot be raised at that moment, Mono only marks it as pending. Code without native calls never
    /// looks at the mark, and unrelated code would get the exception later. So a pending one has to be sent again or reset.
    /// </summary>
    sealed class ThreadAborter
    {
        internal static bool StopsLoops => true;

        delegate IntPtr ExchangeFlags(object internalThread, IntPtr value, IntPtr comparand);

        const BindingFlags AnyVisibility = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const long PendingFlag = 2; // INTERRUPT_ASYNC_REQUESTED_BIT in Mono's threads.c
        const long ProtectedMask = 0xFF << 2; // ABORT_PROT_BLOCK_MASK
        static readonly ExchangeFlags? compareExchangeFlags = CreateFlagsAccessor();
        static readonly MethodInfo? clearState = typeof(Thread).GetMethod("ClrState", AnyVisibility);

        readonly Thread thread = Thread.CurrentThread;
        readonly object? internalThread = typeof(Thread).GetProperty("Internal", AnyVisibility)?.GetValue(Thread.CurrentThread);
        int allowed;
        int sending;
        int uncounted;

        internal static bool IsAbort(Exception exception) => exception is ThreadAbortException;

        bool IsRequested => (thread.ThreadState & ThreadState.AbortRequested) != 0;

        /// <summary>
        /// Raises the exception while the thread allows it. Call it repeatedly until the thread responds.
        /// It does not disturb the cleanup code that runs after the exception arrived.
        /// </summary>
        internal void Send()
        {
            if (Interlocked.CompareExchange(ref sending, 1, 0) != 0)
                return;

            try
            {
                if (Volatile.Read(ref allowed) == 1 && (!IsRequested || TakeBack()))
                    thread.Abort();
            }
            finally
            {
                Volatile.Write(ref sending, 0);
            }
        }

        internal void Allow(bool resume = false) => Volatile.Write(ref allowed, 1);

        /// <summary>
        /// Called by the thread itself. Afterwards, the exception neither arrives nor continues.
        /// Returns whether it was sent since <see cref="Allow"/>.
        /// </summary>
        internal bool Disallow()
        {
            var sent = false;
            try
            {
                Interlocked.Exchange(ref allowed, 0);
                while (Volatile.Read(ref sending) == 1)
                    Thread.Yield();
                sent = IsRequested;
                if (sent)
                    Thread.ResetAbort();
                if (uncounted > 0)
                    SettleCount();
                return sent;
            }
            catch (ThreadAbortException)
            {
                Disallow();
                return true;
            }
        }

        /// <summary>
        /// Removes the mark of a pending exception. Returns false if there is none, for example because it was raised.
        /// Another one must follow at once. Only the thread itself can remove the second mark that makes all its waits return
        /// immediately, and it needs the first one for that. Without it, the next script reload would never end.
        /// </summary>
        bool TakeBack()
        {
            if (compareExchangeFlags == null || clearState == null || internalThread == null)
                return false;

            var flags = ReadFlags();
            if ((flags & PendingFlag) == 0 || !TryChangeFlags(flags, flags & ~PendingFlag))
                return false;

            if ((flags & ProtectedMask) == 0)
                uncounted++;
            clearState.Invoke(null, new[] { internalThread, ThreadState.AbortRequested });
            return true;
        }

        /// <summary>
        /// Mono counts the pending exceptions of the whole process, and all calls of native code are slower until the count is zero.
        /// It only counts down when the thread itself finds a mark. Without a requested abort, this has no other effect.
        /// </summary>
        void SettleCount()
        {
            Thread.Sleep(0); // looks for a mark
            for (; uncounted > 0; uncounted--)
            {
                var flags = ReadFlags();
                if ((flags & (PendingFlag | ProtectedMask)) != 0 || !TryChangeFlags(flags, flags | PendingFlag))
                    return;
                Thread.Sleep(0);
            }
        }

        long ReadFlags() => compareExchangeFlags!(internalThread!, IntPtr.Zero, IntPtr.Zero).ToInt64();

        bool TryChangeFlags(long current, long changed)
            => compareExchangeFlags!(internalThread!, new(changed), new(current)).ToInt64() == current;

        static ExchangeFlags? CreateFlagsAccessor()
        {
            if (typeof(Thread).GetProperty("Internal", AnyVisibility)?.PropertyType.GetField("thread_state", AnyVisibility) is not { } field
                || field.FieldType != typeof(IntPtr))
                return null;

            var pointer = typeof(IntPtr);
            var method = new DynamicMethod(
                nameof(ExchangeFlags),
                pointer,
                new[] { typeof(object), pointer, pointer },
                typeof(ThreadAborter).Module,
                skipVisibility: true
            );
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, typeof(Interlocked).GetMethod(
                nameof(Interlocked.CompareExchange), new[] { pointer.MakeByRefType(), pointer, pointer })!);
            il.Emit(OpCodes.Ret);
            return (ExchangeFlags)method.CreateDelegate(typeof(ExchangeFlags));
        }
    }
}
#endif
