#nullable enable

using System;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    // Versions 0.3.124 to 0.3.136 added a preset per project for low resolution play mode and never removed it.
    [InitializeOnLoad]
    static class GameViewPresetCleanup
    {
        static readonly Regex leftoverName = new(@"^Conduit \d+x\d+ #[0-9a-f]{16}$");

        static GameViewPresetCleanup()
        {
            if (!AssetDatabase.IsAssetImportWorkerProcess())
                EditorApplication.delayCall += Run;
        }

        internal static void Run()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || ConduitGameViewResolution.IsPrepared)
                return;

            try
            {
                var groups = (GameViewSizeGroupType[])Enum.GetValues(typeof(GameViewSizeGroupType));

                // saving an outdated copy would undo what another editor changed. the next start reads the file again.
                if (groups.All(group => FindLeftovers(group).Length == 0) || !GameViewPresets.MatchesFile())
                    return;

                // several build targets share one list, so every selection moves before the first removal
                foreach (var view in GameViewPresets.Views)
                {
                    var selected = GameViewPresets.SelectedIndices(view);
                    foreach (var group in groups)
                        if ((int)group < selected.Length)
                            selected[(int)group] = IndexAfterCleanup(selected[(int)group], FindLeftovers(group));
                }

                foreach (var group in groups)
                    foreach (int index in FindLeftovers(group).Reverse())
                        GameViewPresets.Remove(group, index);

                GameViewPresets.Save();
                GameViewPresets.RefreshViews();
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Warn($"Could not remove old Game View presets: {exception.Message}");
            }
        }

        static int IndexAfterCleanup(int index, int[] leftovers)
            => leftovers.Contains(index) ? 0 : index - leftovers.Count(leftover => leftover < index);

        static int[] FindLeftovers(GameViewSizeGroupType group)
        {
            var names = GameViewPresets.Names(group);
            return Enumerable.Range(0, names.Length)
                .Where(index => leftoverName.IsMatch(names[index]))
                .ToArray();
        }
    }
}
