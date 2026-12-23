#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Conduit
{
    sealed partial class BurstListing
    {
        readonly Dictionary<string, Lazy<string>> continuations = new();
        readonly Queue<string> pageOrder = new();

        internal string Read(string selector, BurstQuery query)
        {
            if (selector.StartsWith("~", StringComparison.Ordinal))
            {
                if (!query.IsDefault)
                    throw new ArgumentException("Paste the continuation into `target` without changing the query.");
                if (!continuations.TryGetValue(selector, out var continuation))
                    throw new ArgumentException("Expired Burst page. Repeat the search on the current result.");
                return continuation.Value;
            }

            var parts = selector.Split('@');
            if (parts.Length > 2)
                throw new ArgumentException("Expected `@line` or `@start-end`.");
            var scope = parts[0].Split('/');
            Function? function = null;
            BurstLoopStats? loop = null;
            if (scope.Length > 1)
            {
                if (!names.TryGetValue(scope[1], out function))
                    throw new ArgumentException($"Unknown Burst function. Open `{reference}` for the current map.");
                if (scope.Length > 2)
                {
                    if (scope.Length != 3 || !scope[2].StartsWith("L", StringComparison.OrdinalIgnoreCase)
                        || !int.TryParse(scope[2].AsSpan(1), out var id)
                        || (loop = Stats(function).Loops.Find(l => l.Id == id)) == null)
                        throw new ArgumentException($"Unknown loop. Open `{Ref(function)}` for the current code.");
                }
            }

            var start = function?.Start ?? 0;
            var end = function?.End ?? lines.Length;
            bool range = parts.Length == 2;
            if (range)
            {
                var bounds = parts[1].Split('-');
                if (bounds.Length > 2 || !Number(bounds[0], out var first) || !Number(bounds[^1], out var last)
                    || first <= start || last < first || last > end)
                    throw new ArgumentException($"Expected listing lines in {start + 1}–{end}.");
                start = bounds.Length == 1 ? Math.Max(start, first - 5) : first - 1;
                end = bounds.Length == 1 ? Math.Min(end, last + 8) : last;
            }

            var view = query.View;
            if (view == "auto")
                view = function != null || range || query.Find.Length > 0 ? "code" : "map";
            if (view != "code" && (range || loop != null) || view == "raw" && function != null)
                throw new ArgumentException("Use a listing range or loop with the code view. For raw output use the root reference.");

            var rows = view switch
            {
                "map" => Overview(query),
                "stats" => Filter(Details(function ?? main), query),
                "remarks" => Remarks(query, function),
                "raw" => RawLines(query),
                _ => Code(query, function, loop, start, end, range),
            };
            var cap = query.Find.Length > 0 ? 100 : view == "map" ? 32 : 240;
            if (query.View == "auto" && function != null && IsAssembly && loop == null && !range
                && query.Find.Length == 0 && Stats(function).InstructionCount > cap)
            {
                var stats = Stats(function);
                if (stats.Loops.Count + stats.DirectCallCount + stats.IndirectCallCount > 0)
                {
                    rows = LargeFunction(function).Concat(rows);
                    cap = 32;
                }
            }
            return Page(rows.GetEnumerator(), query, query.Limit == 0 ? cap : query.Limit, false);

            static bool Number(string s, out int n)
                => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        }

        static IEnumerable<string> Filter(IEnumerable<string> rows, BurstQuery query)
            => query.Find.Length == 0 ? rows : rows.Where(query.Matches);

        IEnumerable<string> RawLines(BurstQuery query)
        {
            using var reader = new StringReader(raw);
            int i = 0;
            while (reader.ReadLine() is { } line)
            {
                i++;
                if (query.Find.Length == 0 || query.Matches(line))
                    yield return $"{i} {line}";
            }
        }

        // Retain a bounded set of resumable reads. A repeated continuation returns the same
        // text instead of advancing twice, even if another agent reads a different result.
        string Page(IEnumerator<string> rows, BurstQuery query, int limit, bool started, int offset = 0)
        {
            query.BeginPage();
            var builder = new StringBuilder();
            builder.AppendLine($"{reference} · {output.Name} · {file}");
            if (started && query.Context.Length != 0)
                builder.AppendLine(query.Context);
            var more = started || rows.MoveNext();
            if (!more)
                builder.AppendLine(query.Find.Length == 0 && query.View == "remarks" ? "No compiler remarks." : "No matches.");
            var maxChars = query.Find.Length > 0 ? 8000 : 18000;
            for (int i = 0; more && i < limit; i++)
            {
                var text = rows.Current;
                var count = text.Length - offset;
                var room = maxChars - builder.Length;
                if (count > room)
                {
                    if (i != 0)
                        break;
                    if (char.IsHighSurrogate(text[offset + room - 1]))
                        room--;
                    builder.Append(text, offset, room).AppendLine();
                    offset += room;
                    break;
                }
                builder.Append(text, offset, count).AppendLine();
                offset = 0;
                more = rows.MoveNext();
            }

            if (more)
            {
                var token = "~" + Guid.NewGuid().ToString("N")[..12];
                if (pageOrder.Count == 32)
                    continuations.Remove(pageOrder.Dequeue());
                pageOrder.Enqueue(token);
                continuations.Add(token, new(() => Page(rows, query, limit, true, offset)));
                builder.AppendLine("Next: " + reference + token);
            }
            else
                rows.Dispose();
            return builder.ToString().TrimEnd('\r', '\n');
        }
    }
}
