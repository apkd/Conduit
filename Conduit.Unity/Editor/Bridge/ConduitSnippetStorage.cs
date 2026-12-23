#nullable enable

using System;
using System.IO;
using System.Linq;
using UnityEditor;

namespace Conduit
{
    // snippet retention is a per-user choice and must not modify project settings
    static class ConduitSnippetStorage
    {
        internal const string PreservePreferenceKey = "Conduit.PreserveSnippets";
        const string ExpirationPreferenceKey = "Conduit.SnippetExpirationDays";

        internal static bool PreserveSnippets
        {
            get => EditorPrefs.GetBool(PreservePreferenceKey, false);
            set
            {
                if (PreserveSnippets == value)
                    return;

                EditorPrefs.SetBool(PreservePreferenceKey, value);
                ConduitConnection.RefreshClientHandshakes();
            }
        }

        /// <summary>Zero keeps preserved snippets forever.</summary>
        internal static int ExpirationDays
        {
            get => EditorPrefs.GetInt(ExpirationPreferenceKey, 0);
            set => EditorPrefs.SetInt(ExpirationPreferenceKey, Math.Max(0, value));
        }

        internal static void DeleteExpired()
        {
            if (ExpirationDays is > 0 and var days)
                DeleteOlderThan(DateTime.UtcNow.AddDays(-days), Path.Combine("Library", "Conduit"));
        }

        // the directory also contains files that are not snippets
        internal static void DeleteOlderThan(DateTime expiration, string directory)
        {
            if (!Directory.Exists(directory))
                return;

            foreach (var path in Directory.GetFiles(directory))
                try
                {
                    if (Path.GetExtension(path) is ".cs" or ".dll" or ".pdb" or ".kind" // older versions wrote .kind files
                        && int.TryParse(Path.GetFileNameWithoutExtension(path), out _)
                        && File.GetLastWriteTimeUtc(path) < expiration)
                        File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ConduitDiagnostics.Warn($"Could not delete the expired snippet '{path}': {exception.Message}");
                }
        }
    }
}
