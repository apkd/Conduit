#nullable enable

using System;
using System.Globalization;
using System.IO;

namespace Conduit
{
    readonly struct RecordOutputPath
    {
        const string OutputDirectoryName = "Recordings";
        static readonly string[] suffixes =
        {
            ".mp4", ".webm", ".gif", ".partial.mp4", ".partial.webm", ".partial.gif", ".recording.mkv", ".palette.png",
        };

        RecordOutputPath(string directory, int index, string extension)
        {
            var baseName = index.ToString(CultureInfo.InvariantCulture);
            AbsolutePath = Path.Combine(directory, baseName + extension);
            PartialPath = Path.Combine(directory, baseName + ".partial" + extension);
            IntermediatePath = Path.Combine(directory, baseName + ".recording.mkv");
            PalettePath = Path.Combine(directory, baseName + ".palette.png");
            RelativePath = $"Library/{OutputDirectoryName}/{baseName}{extension}";
            RelativePartialPath = $"Library/{OutputDirectoryName}/{baseName}.partial{extension}";
            IsMp4 = extension == ".mp4";
        }

        internal string AbsolutePath { get; }
        internal string PartialPath { get; }
        internal string IntermediatePath { get; }
        internal string PalettePath { get; }
        internal string RelativePath { get; }
        internal string RelativePartialPath { get; }
        internal bool IsMp4 { get; }

        internal static RecordOutputPath Allocate(string projectPath, string format)
        {
            var directory = Path.Combine(projectPath, "Library", OutputDirectoryName);
            Directory.CreateDirectory(directory);
            DeleteLeftovers(directory);
            var extension = format switch
            {
                "gif"  => ".gif",
                "webm" => ".webm",
                _      => ".mp4",
            };

            for (var index = FindNextIndex(directory); index < int.MaxValue; ++index)
            {
                var candidate = new RecordOutputPath(directory, index, extension);
                if (IsAvailable(index, directory))
                    return candidate;
            }

            throw new InvalidOperationException("Could not allocate a recording output path.");
        }

        // an Editor that crashed could not delete its temporary files. a video with content may still be playable.
        static void DeleteLeftovers(string directory)
        {
            foreach (var file in new DirectoryInfo(directory).GetFiles())
                if (TryParse(file.Name, out var index, out var suffix)
                    && (suffix is ".partial.webm" or ".partial.gif" or ".palette.png"
                        || suffix is ".partial.mp4" or ".recording.mkv"
                        && (file.Length == 0 || File.Exists(Path.Combine(directory, $"{index}.gif")))))
                    ConduitFileUtility.TryDelete(file.FullName);
        }

        static int FindNextIndex(string directory)
        {
            var nextIndex = 0;
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (!TryParse(Path.GetFileName(path), out var index, out _) || index < nextIndex)
                    continue;

                if (index == int.MaxValue)
                    return 0;

                nextIndex = index + 1;
            }

            return nextIndex;
        }

        /// <summary>Recognizes only the names that recordings get here. Other files belong to the user.</summary>
        static bool TryParse(string fileName, out int index, out string suffix)
        {
            var suffixOffset = Math.Max(0, fileName.IndexOf('.'));
            suffix = fileName.Substring(suffixOffset).ToLowerInvariant();
            return int.TryParse(fileName.AsSpan(0, suffixOffset), NumberStyles.None, CultureInfo.InvariantCulture, out index)
                   && Array.IndexOf(suffixes, suffix) >= 0;
        }

        internal void DeleteTemporaryFiles(bool preservePartial = false)
        {
            if (!preservePartial)
                ConduitFileUtility.TryDelete(PartialPath);

            ConduitFileUtility.TryDelete(IntermediatePath);
            ConduitFileUtility.TryDelete(PalettePath);
        }

        static bool IsAvailable(int index, string directory)
        {
            var baseName = index.ToString(CultureInfo.InvariantCulture);
            return !Array.Exists(suffixes, suffix => File.Exists(Path.Combine(directory, baseName + suffix)));
        }
    }
}
