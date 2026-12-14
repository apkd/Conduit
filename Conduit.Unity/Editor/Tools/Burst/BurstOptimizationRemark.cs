#nullable enable

namespace Conduit
{
    readonly struct BurstOptimizationRemark
    {
        internal readonly string Type;
        internal readonly string Message;
        internal readonly string Pass;
        internal readonly string Reason;
        internal readonly string Function;
        internal readonly string Symbol;
        internal readonly string Source;
        internal readonly string Location;

        internal BurstOptimizationRemark(
            string type,
            string message,
            string pass,
            string reason,
            string symbol,
            string source,
            string location)
        {
            Type = type;
            Message = message;
            Pass = pass;
            Reason = reason;
            Symbol = symbol;
            Function = BurstSymbolFormatter.CleanDiagnosticLine(symbol);
            Source = source;
            Location = location;
        }
    }
}
