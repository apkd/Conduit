#nullable enable

using System;

namespace Conduit
{
    /// <summary>A request the caller can correct. Replies show only the message, without an exception type or stack trace.</summary>
    sealed class ToolInputException : InvalidOperationException
    {
        internal ToolInputException(string message, Exception? innerException = null) : base(message, innerException) { }
    }
}
