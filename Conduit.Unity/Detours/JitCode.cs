#nullable enable

using System;

namespace Conduit
{
    /// <summary>Bounds a compiled method so a patch cannot extend into a neighboring native body.</summary>
    readonly struct JitCode
    {
        internal JitCode(IntPtr start, int size, bool canMove = false)
        {
            Start = start;
            Size = size;
            CanMove = canMove;
        }

        internal IntPtr Start { get; }
        internal int Size { get; }
        /// <summary>Whether the runtime can compile the method again and then use another body.</summary>
        internal bool CanMove { get; }
    }
}
