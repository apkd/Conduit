using System.Text.Json;

namespace Conduit;

public sealed class TimingWriterTests : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("conduit-timing-");

    public void Dispose() => directory.Delete(recursive: true);

    [Test]
    public async Task DisposeFlushesSamplesAndSeparatesPhaseDistributions()
    {
        using (var writer = new TimingWriter(directory.FullName))
        {
            for (int i = 100; i > 0; i--)
                writer.Record(i.ToString(), "run", "success", new Dictionary<string, double> { ["parse"] = i });
            writer.Record("failed", "run", "error", new Dictionary<string, double> { ["parse"] = 500 });
            writer.Record("other", "read", "success", new Dictionary<string, double> { ["parse"] = 800, ["io"] = 12 });
        }

        var rows = File.ReadAllLines(directory.GetFiles("*.jsonl").Single().FullName);
        await Assert.That(rows.Length).IsEqualTo(102);
        using var last = JsonDocument.Parse(rows[^1]);
        await Assert.That(last.RootElement.GetProperty("request_id").GetString()).IsEqualTo("other");
        await Assert.That(last.RootElement.GetProperty("milliseconds").GetProperty("io").GetDouble()).IsEqualTo(12);

        using var summary = JsonDocument.Parse(File.ReadAllBytes(directory.GetFiles("*.summary.json").Single().FullName));
        var phases = summary.RootElement.GetProperty("phases");
        await Assert.That(phases.GetArrayLength()).IsEqualTo(4);
        var parse = phases.EnumerateArray().Single(phase => phase.GetProperty("count").GetInt32() == 100);
        await Assert.That(parse.GetProperty("p50_ms").GetDouble()).IsEqualTo(50);
        await Assert.That(parse.GetProperty("p95_ms").GetDouble()).IsEqualTo(95);
        await Assert.That(parse.GetProperty("p99_ms").GetDouble()).IsEqualTo(99);
    }

    [Test]
    public async Task ReattachedRefreshRecordsOneSampleAtSettlementWithoutDiagnosticText()
    {
        var id = BridgeIdentifiers.CreateRequestId();
        var source = Guid.NewGuid().ToString();
        using (var writer = new TimingWriter(directory.FullName))
        using (var timing = new OperationTiming(writer, BridgeCommandTypes.RefreshAssetDatabase))
        {
            var command = new QueuedProjectCommand(new(directory.FullName),
                new() { CommandType = BridgeCommandTypes.RefreshAssetDatabase }, default, timing: timing);
            timing.Dispatched(id);
            command.ReportCompilationErrors(source);
            command.ReportCompilationErrors(source);
            timing.IncludeUnity([1, 2, -1, double.NaN]);
            command.SetResult(new() { Outcome = ToolOutcome.CompileError, Diagnostic = source });
        }

        var line = File.ReadLines(directory.GetFiles("*.jsonl").Single().FullName).Single();
        await Assert.That(line).DoesNotContain(source);
        await Assert.That(line).DoesNotContain(directory.FullName);
        using var sample = JsonDocument.Parse(line);
        await Assert.That(sample.RootElement.GetProperty("request_id").GetString()).IsEqualTo(id);
        var times = sample.RootElement.GetProperty("milliseconds");
        var reported = times.GetProperty("first_error").GetDouble();
        var remaining = times.GetProperty("error_to_settlement").GetDouble();
        await Assert.That(Math.Abs(reported + remaining - times.GetProperty("total").GetDouble())).IsLessThan(0.001);
        await Assert.That(times.TryGetProperty("unity_queue", out _)).IsTrue();
        await Assert.That(times.TryGetProperty("unity_load", out _)).IsFalse();
        await Assert.That(times.TryGetProperty("unity_invoke", out _)).IsFalse();
    }

    [Test]
    public async Task UnavailableDirectoryDoesNotBreakRecordingOrShutdown()
    {
        var path = Path.Combine(directory.FullName, "occupied");
        File.WriteAllText(path, "existing file");
        using (var writer = new TimingWriter(path))
            writer.Record("request", "run", "success", new Dictionary<string, double> { ["parse"] = 1 });

        await Assert.That(File.ReadAllText(path)).IsEqualTo("existing file");
    }
}
