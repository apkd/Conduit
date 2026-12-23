#nullable enable

using System.Linq;
using UnityEditor;

namespace Conduit
{
    /// <summary>What Unity is doing that could keep tests or Play Mode from starting.</summary>
    readonly struct EditorActivity
    {
        readonly bool isCompiling;
        readonly bool isUpdating;
        readonly bool isPlaying;
        readonly bool willPlay;

        internal EditorActivity(bool isCompiling, bool isUpdating, bool isPlaying, bool willPlay)
            => (this.isCompiling, this.isUpdating, this.isPlaying, this.willPlay) = (isCompiling, isUpdating, isPlaying, willPlay);

        internal static EditorActivity Current
            => new(
                EditorApplication.isCompiling,
                EditorApplication.isUpdating,
                EditorApplication.isPlaying,
                EditorApplication.isPlayingOrWillChangePlaymode
            );

        internal bool IsInPlayMode => isPlaying && willPlay;

        internal bool IsBusy => isCompiling || isUpdating || isPlaying != willPlay;

        /// <summary>Completes a sentence like "Cannot enter Play Mode while Unity is ...".</summary>
        internal string DescribeBusy()
            => string.Join(
                " and ",
                new[]
                {
                    isCompiling ? "compiling scripts" : null,
                    isUpdating ? "updating assets" : null,
                    isPlaying == willPlay ? null : willPlay ? "entering Play Mode" : "leaving Play Mode",
                }.Where(static reason => reason != null)
            );
    }
}
