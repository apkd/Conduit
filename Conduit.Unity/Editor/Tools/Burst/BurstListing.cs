#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace Conduit
{
    // One listing belongs to a single target, architecture and Editor domain. The dump is an
    // export, not the backing store: a later read never opens a user-supplied path.
    sealed partial class BurstListing
    {
        const int MaxListings = 8;
        const long CacheBudget = 128L << 20;
        static readonly List<BurstListing> recent = new();

        readonly string identity;
        readonly string reference;
        readonly string file;
        readonly string raw;
        readonly string[] lines;
        readonly string?[] rendered;
        readonly BurstOutputTarget output;
        readonly BurstTarget target;
        readonly List<Function> functions = new();
        readonly Dictionary<string, Function> names = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Function?> symbols = new(StringComparer.Ordinal);
        readonly Function main;
        readonly long bytes;

        sealed class Function
        {
            internal readonly string Symbol;
            internal readonly string Display;
            internal readonly int Start;
            internal readonly int End;
            internal string Name;
            internal BurstAsmStats? Stats;
            internal Dictionary<string, int>? Labels;
            internal bool ForwardsToMain;

            internal Function(string symbol, int start, int end)
            {
                Symbol = symbol.Trim('"');
                Display = BurstSymbolFormatter.CleanDisplayName(Symbol);
                Start = start;
                End = end;
                Name = ShortName(Display);
            }
        }

        internal BurstListing(BurstTarget target, BurstOutputTarget output, BurstCompilationContext context,
            string listing, string rawDump, string remarks)
        {
            this.target = target;
            this.output = output;
            identity = GetIdentity(target, output);
            reference = GetReference(target, output);
            file = $"Temp/Conduit/Burst/{ShortName(target.DisplayName)}-{output.Name}-{reference[2..]}{output.FileExtension}";
            raw = rawDump;
            lines = BurstOutputFormatter.SplitLines(listing);
            rendered = new string?[lines.Length];
            // budget the raw dump, original and compact lines, and the analysis of visited bodies.
            bytes = 2L * raw.Length + 4L * listing.Length + 96L * lines.Length;
            BurstAsmStats stats;
            if (IsAssembly)
            {
                for (int i = 0; i < lines.Length; i++)
                    lines[i] = BurstSymbolFormatter.NormalizeSourceLocation(lines[i].Trim());

                using var pooled = ConduitPool.GetPooledList<BurstAsmFunctionBlock>(out var blocks);
                stats = BurstAssemblyAnalyzer.Analyze(target, lines, output.Name, blocks, out var selected);
                foreach (var block in blocks)
                {
                    var function = new Function(block.Label, block.Start - 1, block.End);
                    // The selected job body may have a separate hashed entry symbol in compiler notes.
                    function.ForwardsToMain = block.Start != selected.Start &&
                        (stats.EntryForwarders.Contains(function.Symbol)
                        || block.Label.Trim('"').Length == 32 && Guid.TryParseExact(function.Symbol, "N", out _)
                           && BurstFunctionSelector.TryGetForwardedBlock(lines, block, blocks, out var destination)
                           && destination.Start == selected.Start);
                    functions.Add(function);
                }
                main = functions.Find(f => f.Start == selected.Start - 1) ?? Fallback();
            }
            else
            {
                stats = new();
                IndexManagedMethods();
                var method = ShortName(target.JobTypeName.Replace('+', '.')) + "." + target.MethodName + "(";
                main = functions.Find(f => f.Display.Contains(method, StringComparison.Ordinal))
                       ?? functions.Find(f => f.Name == target.MethodName)
                       ?? (functions.Count > 0 ? functions[0] : Fallback());
            }

            main.Stats = stats;
            stats.Context = context;
            ViewBurstAsmTool.ReadOptimizationRemarks(remarks, stats);
            IndexNames();
            IndexSources();

            Function Fallback()
            {
                var function = new Function(target.DisplayName, 0, lines.Length);
                functions.Add(function);
                return function;
            }
        }

        bool IsAssembly => output.OutputKind == BurstOutputKind.Assembly;

        static string GetIdentity(BurstTarget target, BurstOutputTarget output)
            => $"{target.Method?.DeclaringType?.Assembly.GetName().Name}|{target.JobTypeName}|{target.DeclaringTypeName}|{target.DisplayName}|{output.Name}";

        /// <summary>The same in every Editor domain, so a reference can outlive its listing.</summary>
        internal static string GetReference(BurstTarget target, BurstOutputTarget output)
            => "b:" + Hash128.Compute(GetIdentity(target, output)).ToString()[..12];

        static int FindSelectorEnd(string selector)
            => selector.IndexOfAny(new[] { '/', '@', '~' }) is >= 0 and var end ? end : selector.Length;

        static BurstListing? Find(string selector)
        {
            var key = selector[..FindSelectorEnd(selector)];
            return recent.Find(item => item.reference == key);
        }

        internal static bool IsOpen(string selector) => Find(selector) != null;
        string Ref(Function function) => $"{reference}/{function.Name}";

        static string ShortName(string display)
        {
            var end = display.IndexOf('(');
            var name = (end < 0 ? display : display[..end]).Trim().TrimEnd('-', ' ');
            var separator = name.LastIndexOfAny(new[] { '.', ':', ' ' });
            var result = new StringBuilder();
            foreach (var c in name.AsSpan(separator + 1))
            {
                if (c is '<' or '`' || result.Length == 48)
                    break;
                if (char.IsLetterOrDigit(c) || c == '_')
                    result.Append(c);
            }
            return result.Length == 0 ? "body" : result.ToString();
        }

        void IndexNames()
        {
            var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in functions)
            {
                if (f.ForwardsToMain)
                    f.Name = "entry";
                else if (f == main && (f.Symbol.Contains("$BurstDirectCall", StringComparison.Ordinal)
                                       || f.Symbol.Contains("$Invoke(", StringComparison.Ordinal)))
                    f.Name = ShortName(target.MethodName);
                else if (f.Symbol.Length == 32 && Guid.TryParseExact(f.Symbol, "N", out _))
                    f.Name = f == main ? ShortName(target.MethodName) : "entry";
                if (!names.TryAdd(f.Name, f))
                    duplicates.Add(f.Name);
                if (!symbols.TryAdd(f.Symbol, f))
                    symbols[f.Symbol] = null; // a repeated label is never a unique call destination
            }
            names.Clear();
            foreach (var f in functions)
            {
                if (duplicates.Contains(f.Name))
                    f.Name += "-" + Hash128.Compute(BurstSymbolFormatter.RemoveBurstLabelSuffix(f.Symbol)).ToString()[..6];
                var stem = f.Name;
                for (int suffix = 2; !names.TryAdd(f.Name, f); ++suffix)
                    f.Name = $"{stem}-{suffix}";
            }
        }

        void IndexManagedMethods()
        {
            // CIL uses a comment followed by a managed signature; LLVM names can be quoted.
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (output.OutputKind == BurstOutputKind.Cil)
                {
                    if (!line.StartsWith("// IL Method:", StringComparison.Ordinal))
                        continue;
                    var start = i;
                    while (i + 1 < lines.Length && !lines[i + 1].TrimStart().StartsWith("// IL Method:", StringComparison.Ordinal))
                        i++;
                    var signature = start + 1;
                    while (signature <= i && (string.IsNullOrWhiteSpace(lines[signature]) || lines[signature].TrimStart().StartsWith("//", StringComparison.Ordinal)))
                        signature++;
                    functions.Add(new(signature <= i ? lines[signature].Trim() : line[13..].Trim(), start, i + 1));
                }
                else if (line.StartsWith("define ", StringComparison.Ordinal))
                {
                    var at = line.IndexOf('@');
                    if (at < 0 || at + 1 >= line.Length)
                        continue;
                    var quoted = line[at + 1] == '"';
                    var end = quoted ? line.IndexOf('"', at + 2) : line.IndexOf('(', at + 1);
                    if (end < 0)
                        continue;
                    var start = i;
                    while (!(i == start ? line.EndsWith("}", StringComparison.Ordinal) : lines[i].Trim() == "}")
                        && i + 1 < lines.Length
                        && !lines[i + 1].TrimStart().StartsWith("define ", StringComparison.Ordinal))
                        i++;
                    functions.Add(new(line[(at + 1)..end], start, i + 1));
                }
            }
        }

        Function? FunctionAt(int line)
        {
            int lo = 0, hi = functions.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                var f = functions[mid];
                if (line < f.Start)
                    hi = mid - 1;
                else if (line >= f.End)
                    lo = mid + 1;
                else
                    return f;
            }
            return null;
        }

        BurstAsmStats Stats(Function f)
        {
            if (f.Stats != null)
                return f.Stats;
            if (!IsAssembly)
                return main.Stats!;
            var stats = BurstAssemblyAnalyzer.AnalyzeLines(lines, f.Start + 1, f.End,
                BurstLoopAnalyzer.SupportsNativeLoopAnalysis(output.Name, lines, f.Start, f.End));
            stats.Context = main.Stats!.Context;
            stats.AnalyzedFunction = f.Display;
            return f.Stats = stats;
        }

        internal string Publish(BurstQuery query)
        {
            var previous = recent.Find(item => item.reference == reference);
            if (previous != null && previous.identity != identity)
                throw new InvalidOperationException("Burst reference collision. The previous listing was not replaced.");

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, raw);
            if (previous != null)
                recent.Remove(previous);
            if (bytes > CacheBudget)
                return $"The Burst listing is too large to browse. Full compiler output: {file}";
            recent.Add(this);
            long total = bytes;
            for (int i = recent.Count - 2; i >= 0; i--)
            {
                total += recent[i].bytes;
                if (total > CacheBudget || recent.Count - i > MaxListings)
                {
                    recent.RemoveRange(0, i + 1);
                    break;
                }
            }
            return Read("", query);
        }

        internal static string Browse(string selector, BurstQuery query)
        {
            var end = FindSelectorEnd(selector);
            var listing = Find(selector)
                ?? throw new ArgumentException($"Unknown Burst reference `{selector[..end]}`. Compile the target by name.");
            if (!string.IsNullOrWhiteSpace(query.Cpu) && !string.Equals(query.Cpu.Trim(), listing.output.Name, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"This result is for `{listing.output.Name}`. Compile the target by name to change `cpu`.");
            recent.Remove(listing);
            recent.Add(listing);
            return listing.Read(selector[end..], query);
        }
    }
}
