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
        readonly bool isLocked;

        internal EditorActivity(bool isCompiling, bool isUpdating, bool isPlaying, bool willPlay, bool isLocked = false)
            => (this.isCompiling, this.isUpdating, this.isPlaying, this.willPlay, this.isLocked) = (isCompiling, isUpdating, isPlaying, willPlay, isLocked);

        internal static EditorActivity Current
            => new(
                EditorApplication.isCompiling,
                EditorApplication.isUpdating,
                EditorApplication.isPlaying,
                EditorApplication.isPlayingOrWillChangePlaymode,
                ScriptCompilation.IsLocked
            );

        internal bool IsInPlayMode => isPlaying && willPlay;

        internal bool IsBusy => isCompiling || isUpdating || isPlaying != willPlay;

        /// <summary>Completes a sentence like "Cannot enter Play Mode while Unity is ..." and says what to do about it.</summary>
        internal string DescribeBusy()
            => $"{Describe()}. {(isCompiling && isLocked ? AssetImportMonitor.UnlockAdvice : "Try again when it finishes.")}";

        string Describe()
            => string.Join(
                " and ",
                new[]
                {
                    isCompiling ? isLocked ? $"unable to compile scripts, because {AssetImportMonitor.LockedReason}" : "compiling scripts" : null,
                    isUpdating ? "updating assets" : null,
                    isPlaying == willPlay ? null : willPlay ? "entering Play Mode" : "leaving Play Mode",
                }.Where(static reason => reason != null)
            );
    }
}
