#nullable enable

using System;
using System.Collections.Generic;
using UnityEditor.Profiling;
using UnityEditorInternal;

namespace Conduit
{
    static partial class ProfilerTool
    {
        static volatile bool historyChanged;
        static CaptureAnalysis? analysis;

        // Unity owns the native views. Only managed values from stopped captures may outlive a read.
        sealed class CaptureAnalysis
        {
            internal const long BrowseBudget = 8L << 20;
            long remaining = (64L << 20) - BrowseBudget;
            internal readonly int First = ProfilerDriver.firstFrameIndex;
            internal readonly int Last = ProfilerDriver.lastFrameIndex;
            internal readonly Dictionary<int, (FrameStats Stats, ProfilerThreadInfo[] Threads)> Frames = new();
            internal readonly Dictionary<int, long> FrameGc = new();
            internal readonly Dictionary<(int, string), SampleRow[]> Overviews = new();
            internal readonly Dictionary<(SamplePath?, string, uint), SamplePath> Paths = new();
            internal (int Frame, string? Thread, List<HierarchyRow> Rows, float Ms, int Workers, string Summary) Browse;

            // a large sequential scan must not evict the same rows it will want on the next pass.
            internal bool Reserve(long bytes)
            {
                if (bytes > remaining)
                    return false;
                remaining -= bytes;
                return true;
            }
        }

        static void BeginAnalysis()
        {
            if (analysis != null && (analysis.First != ProfilerDriver.firstFrameIndex
                || analysis.Last > ProfilerDriver.lastFrameIndex))
                InvalidateReferences();
            if (historyChanged || ProfilerDriver.enabled || analysis?.Last != ProfilerDriver.lastFrameIndex)
            {
                historyChanged = false;
                analysis = ProfilerDriver.enabled ? null : new CaptureAnalysis();
            }
        }

        sealed class SamplePath : IEquatable<SamplePath>
        {
            internal readonly SamplePath? Parent;
            internal readonly string Name;
            internal readonly uint Identity;
            internal readonly int Length;
            readonly string formattedName;
            string? fullName;

            internal SamplePath(SamplePath? parent, string name, uint identity)
            {
                Parent = parent;
                Name = name;
                Identity = identity;
                Length = parent == null ? name.Length : parent.Length + 1 + name.Length;
                formattedName = ProfilerValueFormatter.FormatSampleName(name);
            }

            internal string FullName => fullName ??= Parent == null ? Name : $"{Parent.FullName}/{Name}";

            // paths outside the cache budget still belong to the same distribution.
            public bool Equals(SamplePath? other)
                => ReferenceEquals(this, other) || other != null && Identity == other.Identity && FullName == other.FullName;

            public override bool Equals(object? obj) => obj is SamplePath other && Equals(other);
            public override int GetHashCode() => unchecked((int)Identity);

            internal bool Matches(string selector, bool byName)
                => string.Equals(Name, selector, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(formattedName, selector, StringComparison.OrdinalIgnoreCase)
                   || !byName && (string.Equals(FullName, selector, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(ProfilerValueFormatter.FormatSamplePath(FullName), selector, StringComparison.OrdinalIgnoreCase));
        }

        static bool TryReadOverview(int frame, string thread, out SampleRow[] rows, out string diagnostic)
        {
            var key = (frame, Thread: thread.ToLowerInvariant());
            diagnostic = "";
            if (analysis != null && analysis.Overviews.TryGetValue(key, out rows))
                return true;

            using var pooledSamples = ConduitPool.GetPooledList<SampleRow>(out var samples);
            using var pooledIds = ConduitPool.GetPooledDictionary<uint, int>(out var ids);
            var cache = analysis;
            if (key.Thread == "all_workers")
            {
                if (!TryBuildWorkerHierarchy(frame, out var root, out var ms, out _, out _, out diagnostic, includeSamples: false))
                {
                    rows = Array.Empty<SampleRow>();
                    return false;
                }
                AppendWorker(root, null, ms);
            }
            else
            {
                using var hierarchy = OpenThreadHierarchy(frame, thread, out diagnostic);
                if (hierarchy == null)
                {
                    rows = Array.Empty<SampleRow>();
                    return false;
                }
                var ms = hierarchy.frameTimeMs;
                ReadHierarchy<SamplePath>(hierarchy, (parent, name, identity, item, childCount) =>
                    Append(parent, name, identity, new()
                    {
                        ChildCount = childCount, FrameTimeMs = ms,
                        TotalMs = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnTotalTime),
                        SelfMs = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnSelfTime),
                        GcBytes = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnGcMemory),
                    }));
            }
            rows = samples.ToArray();
            if (cache != null && cache.Reserve(128L + 48L * rows.Length + 2L * thread.Length))
                cache.Overviews.Add(key, rows);
            return true;

            void AppendWorker(HierarchyRow row, SamplePath? parent, float ms)
            {
                var path = Append(parent, row.Name, row.IdentityHash, new()
                {
                    ChildCount = row.Children.Count, FrameTimeMs = ms,
                    TotalMs = row.TotalMs, SelfMs = row.SelfMs, GcBytes = row.GcBytes,
                });
                foreach (var child in row.Children)
                    AppendWorker(child, path, ms);
            }

            SamplePath Append(SamplePath? parent, string name, uint identity, SampleRow sample)
            {
                // common paths occur in hundreds of frames. Share the names, not the measurements.
                var pathKey = (parent, name, identity);
                if (cache == null || !cache.Paths.TryGetValue(pathKey, out var path))
                {
                    path = new(parent, name, identity);
                    if (cache != null && cache.Reserve(256L + 4L * name.Length + 2L * path.Length))
                        cache.Paths.Add(pathKey, path);
                    else
                        cache = null;
                }
                ids.TryGetValue(identity, out var count);
                sample.Path = path;
                sample.Occurrence = ids[identity] = count + 1;
                samples.Add(sample);
                return path;
            }
        }

        static bool TryReadBrowseTree(int frame, string thread, out List<HierarchyRow> rows,
            out float ms, out int workers, out string summary, out string diagnostic)
        {
            if (analysis != null && analysis.Browse.Frame == frame
                && string.Equals(analysis.Browse.Thread, thread, StringComparison.OrdinalIgnoreCase))
            {
                (_, _, rows, ms, workers, summary) = analysis.Browse;
                diagnostic = "";
                return true;
            }

            rows = new();
            HierarchyRow root;
            if (string.Equals(thread, "all_workers", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryBuildWorkerHierarchy(frame, out root, out ms, out workers, out summary, out diagnostic, includeSamples: true))
                    return false;
            }
            else
            {
                using var hierarchy = OpenThreadHierarchy(frame, thread, out diagnostic);
                workers = 0;
                summary = "";
                ms = hierarchy?.frameTimeMs ?? 0;
                if (hierarchy == null)
                    return false;
                root = BuildHierarchy(hierarchy, includeSamples: true);
            }

            Flatten(root, rows);
            using var pooledIds = ConduitPool.GetPooledDictionary<uint, int>(out var ids);
            long bytes = 256 + 2L * (summary.Length + thread.Length);
            foreach (var row in rows)
            {
                row.MergedChildren = null;
                ids.TryGetValue(row.IdentityHash, out var count);
                row.PublicId = FormatPublicId(row.IdentityHash, ids[row.IdentityHash] = count + 1);
                bytes += 384L + 2L * row.Name.Length + 8L * (row.Children.Capacity + row.Sources!.Capacity);
            }
            if (analysis != null && bytes <= CaptureAnalysis.BrowseBudget)
                analysis.Browse = (frame, thread, rows, ms, workers, summary);
            return true;
        }
    }
}
