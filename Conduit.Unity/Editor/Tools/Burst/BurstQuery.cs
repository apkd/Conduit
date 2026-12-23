#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Conduit
{
    // parse before invoking Burst: a bad pattern must not pay for a fresh compilation.
    sealed class BurstQuery
    {
        internal readonly string Cpu;
        internal readonly string View;
        internal readonly string Find;
        internal readonly int Limit;
        internal string Context = "";
        readonly Regex? pattern;
        long deadline;

        internal BurstQuery(string[]? args)
        {
            Cpu = Arg(0);
            View = Arg(1).ToLowerInvariant() switch
            {
                "" or "auto" => "auto",
                "stats" => "stats",
                "code" => "code",
                "remarks" => "remarks",
                "raw" => "raw",
                _ => throw new ArgumentException("Expected view: auto, stats, code, remarks or raw."),
            };
            Find = Arg(2);
            if (Find.Length > 1024)
                throw new ArgumentException("Narrow the search to at most 1024 characters.");
            if (string.Equals(Arg(3), "true", StringComparison.OrdinalIgnoreCase))
            {
                if (Find.Length == 0)
                    throw new ArgumentException("Specify find when using regex.");
                try
                {
                    pattern = new Regex(Find, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
                }
                catch (ArgumentException exception)
                {
                    throw new ArgumentException($"Invalid regular expression: {exception.Message}", exception);
                }
            }
            if (Arg(4).Length != 0 && (!int.TryParse(Arg(4), NumberStyles.None, CultureInfo.InvariantCulture, out Limit)
                || Limit is < 1 or > 500))
                throw new ArgumentException("Expected a limit between 1 and 500 lines.");

            string Arg(int i) => args != null && i < args.Length ? args[i] ?? "" : "";
        }

        internal bool MatchRendered => pattern != null || Find.Contains(" ", StringComparison.Ordinal);

        internal bool IsDefault => View == "auto" && Find.Length == 0 && Limit == 0;

        internal void BeginPage() => deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;

        internal bool Matches(string value)
        {
            if (pattern == null)
                return value.IndexOf(Find, StringComparison.OrdinalIgnoreCase) >= 0;
            // the regex timeout bounds one line; bound many costly matches as well.
            if (Stopwatch.GetTimestamp() > deadline)
                throw Timeout();
            try
            {
                return pattern.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                throw Timeout();
            }

            static ArgumentException Timeout() => new("Burst search timed out. Narrow the scope or simplify the expression.");
        }
    }
}
