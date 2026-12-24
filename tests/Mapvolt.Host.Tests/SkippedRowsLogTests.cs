using System.Collections.Immutable;
using System.IO.Pipelines;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

public sealed class SkippedRowsLogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Now;

        public void Advance(TimeSpan span) => Now += (long)span.TotalMilliseconds;
    }

    private sealed class Result(ImmutableArray<(string Layer, int Rows)> skipped) : MapResult
    {
        public override string ContentType => "image/png";
        public override long Length => 0;
        public override ImmutableArray<(string Stage, double Milliseconds)> Timings => [];
        public override int FeatureCount => 0;
        public override ImmutableArray<(string Layer, int Rows)> SkippedRows => skipped;

        public override ValueTask CopyToAsync(PipeWriter output, CancellationToken ct) => ValueTask.CompletedTask;

        public override void Dispose() { }
    }

    private sealed class Renderer(Func<MapResult> result) : IMapRenderer
    {
        public ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct) =>
            new(result());
    }

    private static (SkippedRowsLog Log, StringWriter Output, Clock Clock) Make(params (string, int)[] skipped)
    {
        var output = new StringWriter();
        var clock = new Clock();
        var logger = new LineLoggerProvider(Secrets.None, output).CreateLogger("Mapvolt.Host.SkippedRowsLog");
        var log = new SkippedRowsLog(new Renderer(() => new Result([.. skipped])), new Wrapper(logger), clock);
        return (log, output, clock);
    }

    private sealed class Wrapper(ILogger inner) : ILogger<SkippedRowsLog>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private static async Task RenderAsync(SkippedRowsLog log) => (await log.RenderAsync(null!, null!, Ct)).Dispose();

    private static string[] Lines(StringWriter output) =>
        output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public async Task A_layer_with_missing_rows_gets_one_line_with_its_name_and_number()
    {
        var (log, output, _) = Make(("parcels", 12));

        await RenderAsync(log);

        var line = Assert.Single(Lines(output));
        Assert.Contains(
            "Layer parcels: a map was drawn without 12 rows of the table. Look there for geometry that Mapvolt "
                + "cannot draw: a TIN, triangle or polyhedral surface, damaged geometry, or a place far outside the area "
                + "of the table's coordinate system.",
            line,
            StringComparison.Ordinal
        );
        Assert.Contains(" warn ", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_map_without_missing_rows_writes_nothing()
    {
        var (log, output, _) = Make();

        await RenderAsync(log);

        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task The_same_layer_is_written_once_a_minute_and_another_layer_at_once()
    {
        var (log, output, clock) = Make(("parcels", 3), ("roads", 1));

        await RenderAsync(log);
        clock.Advance(TimeSpan.FromSeconds(59));
        await RenderAsync(log);
        Assert.Equal(2, Lines(output).Length);

        clock.Advance(TimeSpan.FromSeconds(1));
        await RenderAsync(log);

        Assert.Equal(4, Lines(output).Length);
    }
}
