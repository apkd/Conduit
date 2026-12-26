#nullable enable

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Conduit
{
    /// <summary>Awaits any returned value that follows the awaitable pattern, such as a task, value task or Unity Awaitable.</summary>
    readonly struct SnippetResultAwaiter : INotifyCompletion
    {
        readonly INotifyCompletion awaiter;

        SnippetResultAwaiter(INotifyCompletion awaiter) => this.awaiter = awaiter;

        internal static bool TryCreate(object? value, out SnippetResultAwaiter result)
        {
            // the awaiter of an AsyncOperation is an extension method.
            if (value is AsyncOperation operation)
                value = Awaitable.FromAsyncOperation(operation);
            var awaiter = value?.GetType().GetMethod("GetAwaiter", Type.EmptyTypes)?.Invoke(value, null) as INotifyCompletion;
            result = new(awaiter!);
            return awaiter != null;
        }

        public SnippetResultAwaiter GetAwaiter() => this;

        public bool IsCompleted => (bool)awaiter.GetType().GetProperty("IsCompleted")!.GetValue(awaiter)!;

        public void OnCompleted(Action continuation) => awaiter.OnCompleted(continuation);

        public object? GetResult()
        {
            var result = awaiter.GetType().GetMethod("GetResult", Type.EmptyTypes)!.Invoke(awaiter, null);
            // Mono implements non-generic tasks as Task<VoidTaskResult>.
            return result?.GetType().FullName == "System.Threading.Tasks.VoidTaskResult" ? null : result;
        }
    }
}
