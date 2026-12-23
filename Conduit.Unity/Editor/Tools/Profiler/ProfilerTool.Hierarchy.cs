#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor.Profiling;
using UnityEditorInternal;

namespace Conduit
{
    static partial class ProfilerTool
    {
        static HierarchyFrameDataView? OpenThreadHierarchy(int frame, string selector, out string diagnostic)
        {
            if (!TryResolveThread(frame, selector, out var thread, out diagnostic))
                return null;

            var hierarchy = ProfilerDriver.GetHierarchyFrameDataView(
                frame, thread.Index, HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName,
                HierarchyFrameDataView.columnDontSort, false);
            if (hierarchy.valid)
                return hierarchy;

            hierarchy.Dispose();
            diagnostic = $"No hierarchy data is available for frame {frame} thread {thread.Index}.";
            return null;
        }

        static bool TryBuildWorkerHierarchy(
            int frameIndex,
            out HierarchyRow root,
            out float frameTimeMs,
            out int aggregateWorkerCount,
            out string threadSummary,
            out string diagnostic,
            bool includeSamples
        )
        {
            root = CreateWorkerAggregateRoot();
            frameTimeMs = 0;
            aggregateWorkerCount = 0;
            threadSummary = string.Empty;
            using var pooledLabels = ConduitPool.GetPooledList<string>(out var labels);
            for (var threadIndex = 0; TryReadThread(frameIndex, threadIndex, out var thread); ++threadIndex)
            {
                if (!ProfilerThreadLabels.TryParseJobWorkerIndex(thread, out var workerIndex))
                    continue;

                using var hierarchy = ProfilerDriver.GetHierarchyFrameDataView(
                    frameIndex,
                    thread.Index,
                    HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName,
                    HierarchyFrameDataView.columnDontSort,
                    false
                );

                if (!hierarchy.valid)
                    continue;

                if (labels.Count == 0)
                    frameTimeMs = hierarchy.frameTimeMs;

                MergeWorkerHierarchy(root, BuildHierarchy(hierarchy, includeSamples));
                labels.Add(ProfilerThreadLabels.FormatWorkerLabel(workerIndex));
            }

            if (labels.Count == 0)
            {
                diagnostic = $"No Job Worker hierarchy data is available for frame {frameIndex}.";
                return false;
            }

            aggregateWorkerCount = labels.Count;
            if (includeSamples)
                threadSummary =
                    $"Threads: {ProfilerThreadLabels.FormatThreadLabels(labels)}\n" +
                    $"Aggregation: {labels.Count.ToString(CultureInfo.InvariantCulture)} Job Worker threads; total/self/GC/calls are summed, mean/min/max use workers containing each path.";
            diagnostic = string.Empty;
            return true;
        }

        static HierarchyRow CreateWorkerAggregateRoot() =>
            new()
            {
                Name = "Job Workers",
                IdentityHash = StableHash("Job Workers[1]"),
            };

        static void MergeWorkerHierarchy(HierarchyRow aggregate, HierarchyRow workerRoot)
        {
            AddWorkerMetrics(aggregate, workerRoot);

            // worker-specific roots are discarded so equivalent job paths merge
            foreach (var child in workerRoot.Children)
                MergeHierarchyRow(aggregate, child);
        }

        static void MergeHierarchyRow(HierarchyRow parent, HierarchyRow source)
        {
            // all worker trees share this index so merging stays linear in the number of samples.
            var childrenByName = parent.MergedChildren ??= new(StringComparer.Ordinal);
            if (!childrenByName.TryGetValue(source.Name, out var target))
            {
                target = new()
                {
                    Parent = parent,
                    Name = source.Name,
                    Depth = parent.Depth + 1,
                    IdentityHash = AppendIdentitySegment(
                        parent.IdentityHash,
                        NormalizeIdentitySegment(source.Name),
                        1,
                        includeSeparator: true
                    ),
                };
                parent.Children.Add(target);
                childrenByName.Add(source.Name, target);
            }

            AddWorkerMetrics(target, source);
            foreach (var child in source.Children)
                MergeHierarchyRow(target, child);
        }

        static void AddWorkerMetrics(HierarchyRow target, HierarchyRow source)
        {
            target.MinTotalMs = target.ContributingWorkerCount == 0
                ? source.TotalMs
                : Math.Min(target.MinTotalMs, source.TotalMs);
            target.MaxTotalMs = Math.Max(target.MaxTotalMs, source.TotalMs);
            target.ContributingWorkerCount++;
            target.TotalMs += source.TotalMs;
            target.SelfMs += source.SelfMs;
            target.GcBytes += source.GcBytes;
            target.Calls += source.Calls;
            if (source.Sources != null)
                (target.Sources ??= new()).AddRange(source.Sources);
        }

        static HierarchyRow BuildHierarchy(HierarchyFrameDataView hierarchy, bool includeSamples)
            => ReadHierarchy<HierarchyRow>(hierarchy, (parent, name, identity, item, childCount) =>
            {
                var row = new HierarchyRow
                {
                    Parent = parent, Name = name, Depth = parent == null ? 0 : parent.Depth + 1,
                    IdentityHash = identity,
                    TotalMs = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnTotalTime),
                    SelfMs = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnSelfTime),
                    GcBytes = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnGcMemory),
                    Calls = ReadColumn(hierarchy, item, HierarchyFrameDataView.columnCalls),
                };
                row.Children.Capacity = childCount;
                parent?.Children.Add(row);
                if (includeSamples)
                {
                    // item IDs belong to this view; only raw sample indices survive its disposal.
                    using var pooledSamples = ConduitPool.GetPooledList<int>(out var samples);
                    hierarchy.GetItemRawFrameDataViewIndices(item, samples);
                    row.Sources = new(samples.Count);
                    foreach (var sample in samples)
                        row.Sources.Add((hierarchy.threadIndex, sample));
                }
                return row;
            });

        // use the same native traversal and identity order for compact measurements and detailed trees.
        static T ReadHierarchy<T>(HierarchyFrameDataView hierarchy, Func<T?, string, uint, int, int, T> visit)
            where T : class
        {
            var root = hierarchy.GetRootItemID();
            var name = hierarchy.GetItemName(root) ?? "<unnamed>";
            return Read(root, null, name, AppendIdentitySegment(2166136261, NormalizeIdentitySegment(name), 1, false));

            T Read(int item, T? parent, string itemName, uint identity)
            {
                using var pooledChildren = ConduitPool.GetPooledList<int>(out var children);
                hierarchy.GetItemChildren(item, children);
                var row = visit(parent, itemName, identity, item, children.Count);
                if (children.Count == 0)
                    return row;

                using var pooledOccurrences = ConduitPool.GetPooledDictionary<string, int>(out var occurrences);
                foreach (var child in children)
                {
                    var childName = hierarchy.GetItemName(child) ?? "<unnamed>";
                    var segment = NormalizeIdentitySegment(childName);
                    occurrences.TryGetValue(segment, out var occurrence);
                    occurrences[segment] = ++occurrence;
                    Read(child, row, childName, AppendIdentitySegment(identity, segment, occurrence, true));
                }
                return row;
            }
        }

        static string FormatPublicId(uint identity, int occurrence)
            => occurrence == 1 ? StableId(identity) : $"{StableId(identity)}-{occurrence.ToString(CultureInfo.InvariantCulture)}";

        static HierarchyRow? ResolveRoot(
            HierarchyRow root,
            IReadOnlyList<HierarchyRow> rows,
            string selector,
            List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(selector))
                return root;

            foreach (var row in rows)
                if (string.Equals(row.PublicId, selector, StringComparison.Ordinal))
                    return row;

            if (selector.IndexOf('/') >= 0)
                foreach (var row in rows)
                    if (MatchesSample(row, BuildDisplayPath(row), selector))
                        return row;

            using var pooledExactMatches = ConduitPool.GetPooledList<HierarchyRow>(out var exactMatches);
            foreach (var row in rows)
                if (string.Equals(row.Name, selector, StringComparison.Ordinal))
                    exactMatches.Add(row);

            if (exactMatches.Count == 0)
                foreach (var row in rows)
                    if (MatchesSample(row, BuildDisplayPath(row), selector))
                        exactMatches.Add(row);

            if (exactMatches.Count == 0)
                return null;

            exactMatches.Sort((left, right) => right.TotalMs.CompareTo(left.TotalMs));
            if (exactMatches.Count > 1)
                warnings.Add("root_matched_multiple_items_used_highest_total_ms");

            return exactMatches[0];
        }

        static void SelectVisibleRows(
            HierarchyRow root,
            int depth,
            string sort,
            bool onlyNonTrivial,
            float frameTimeMs,
            HashSet<HierarchyRow> visibleRows)
        {
            Mark(root, 0);

            bool Mark(HierarchyRow row, int relativeDepth)
            {
                if (relativeDepth >= depth)
                    return false;

                var selfVisible = ReferenceEquals(row, root) || !onlyNonTrivial || IsNonTrivial(row, sort, frameTimeMs);
                var childVisible = false;
                foreach (var child in row.Children)
                    childVisible |= Mark(child, relativeDepth + 1);

                if (!selfVisible && !childVisible)
                    return false;

                visibleRows.Add(row);
                return true;
            }
        }

        static bool IsNonTrivial(HierarchyRow row, string sort, float frameTimeMs)
        {
            var thresholdMs = GetTrivialMs(frameTimeMs);
            return sort switch
            {
                "self_ms"  => row.SelfMs >= thresholdMs,
                "gc_bytes" => row.GcBytes > 0,
                "calls"    => row.Calls > 1 || row.TotalMs >= thresholdMs,
                _          => row.TotalMs >= thresholdMs,
            };
        }

        static double GetTrivialMs(float frameTimeMs) => Math.Max(0.001, frameTimeMs * 0.01);

    }
}
