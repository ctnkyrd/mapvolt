using System.Collections.Immutable;
using System.IO.Pipelines;
using Mapvolt.Core;
using Mapvolt.Engine;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// EPSG:3857 and EPSG:4326 with the spherical formula, and EPSG:5254 as an example of a CRS whose first axis is
/// north (proj.db 9.9.0: axis 1 "Northing", axis 2 "Easting"). The formula is checked against PostGIS in
/// <see cref="CapabilitiesTests"/>.
/// </summary>
internal sealed class FakeProjection : IProjection
{
    private const double Radius = 6378137;
    private const double Edge = Radius * Math.PI;

    public static readonly Crs Mercator = new("EPSG:3857", false, false, 1, new Box(-Edge, -Edge, Edge, Edge));
    public static readonly Crs Wgs84 = new("EPSG:4326", true, true, Math.PI / 180, new Box(-180, -90, 180, 90));
    public static readonly Crs Crs84 = Wgs84 with { Id = "CRS:84", NorthFirst = false };
    public static readonly Crs Tm30 = new("EPSG:5254", true, false, 1, new Box(200_000, 3_900_000, 800_000, 4_700_000));

    /// <summary>Counts what was created in slots and what is still alive there.</summary>
    public int StatesCreated { get; private set; }
    public int StatesAlive { get; private set; }

    public Crs Resolve(string id) =>
        id switch
        {
            "EPSG:3857" => Mercator,
            "EPSG:4326" => Wgs84,
            "EPSG:5254" => Tm30,
            _ => throw new InvalidOperationException($"The WMS asked the projection for '{id}'."),
        };

    public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) => throw new NotSupportedException();

    public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box)
    {
        _ = slot.State(() => new State(this));
        return (from.Id, to.Id) switch
        {
            ("EPSG:4326", "EPSG:3857") => new Box(X(box.MinX), Y(box.MinY), X(box.MaxX), Y(box.MaxY)),
            ("EPSG:3857", "EPSG:4326") => new Box(Lon(box.MinX), Lat(box.MinY), Lon(box.MaxX), Lat(box.MaxY)),
            // Not a projection, only fixed numbers for the tests of axis order.
            ("EPSG:4326", "EPSG:5254") => new Box(250_000, 4_000_000, 750_000, 4_600_000),
            ("EPSG:5254", "EPSG:4326") => new Box(27, 35, 33, 42),
            _ => null,
        };
    }

    public static double X(double lon) => Radius * lon * Math.PI / 180;

    public static double Y(double lat) => Radius * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360));

    public static double Lon(double x) => x / Radius * 180 / Math.PI;

    public static double Lat(double y) => (2 * Math.Atan(Math.Exp(y / Radius)) - Math.PI / 2) * 180 / Math.PI;

    public PixelBatch ToPixels(
        ICpuSlot slot,
        GeometryBatch batch,
        Crs from,
        MapView view,
        float thinning,
        IMemoryLease memory
    ) => throw new NotSupportedException();

    public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => throw new NotSupportedException();

    private sealed class State : IDisposable
    {
        private readonly FakeProjection _owner;

        public State(FakeProjection owner)
        {
            _owner = owner;
            owner.StatesCreated++;
            owner.StatesAlive++;
        }

        public void Dispose() => _owner.StatesAlive--;
    }
}

internal sealed class FakeRenderer : IMapRenderer
{
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5];

    /// <summary>What every map sends.</summary>
    public byte[] Picture { get; set; } = Png;

    public MapRequest? Last { get; set; }
    public int DisposedMaps { get; set; }
    public Func<CancellationToken, Task>? Before { get; set; }

    /// <summary>A client has the last byte a moment before the server gives the map back, so a test has to wait.</summary>
    public async Task GivesBackAsync(int maps)
    {
        for (var i = 0; DisposedMaps < maps && i < 500; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal(maps, DisposedMaps);
    }

    /// <summary>Sees what is asked, and draws in place of this class unless it gives null.</summary>
    public Func<Snapshot, MapRequest, CancellationToken, ValueTask<MapResult>?>? Instead { get; set; }

    /// <summary>Throws after the first bytes have been sent.</summary>
    public bool BreakWhileSending { get; set; }

    public async ValueTask<MapResult> RenderAsync(Snapshot snapshot, MapRequest request, CancellationToken ct)
    {
        Last = request;
        if (Instead?.Invoke(snapshot, request, ct) is { } drawn)
        {
            return await drawn;
        }
        if (Before is { } before)
        {
            await before(ct);
        }
        return new Map(this);
    }

    private sealed class Map(FakeRenderer owner) : MapResult
    {
        public override string ContentType => "image/png";
        public override long Length => owner.Picture.Length;
        public override ImmutableArray<(string Stage, double Milliseconds)> Timings =>
            [("fetch", 2.5), ("draw", 1234.5678)];
        public override int FeatureCount => 7;
        public override ImmutableArray<(string Layer, int Rows)> SkippedRows => [];

        public override async ValueTask CopyToAsync(PipeWriter output, CancellationToken ct)
        {
            if (owner.BreakWhileSending)
            {
                await output.WriteAsync(Png.AsMemory(0, 4), ct);
                throw new InvalidOperationException("broken while sending");
            }
            // In pieces, each flushed, as the map of the Engine does it.
            for (var sent = 0; sent < owner.Picture.Length; )
            {
                var length = Math.Min(32 * 1024, owner.Picture.Length - sent);
                owner.Picture.AsSpan(sent, length).CopyTo(output.GetSpan(length));
                output.Advance(length);
                sent += length;
                if ((await output.FlushAsync(ct)).IsCompleted)
                {
                    return;
                }
            }
        }

        public override void Dispose() => owner.DisposedMaps++;
    }
}

internal sealed class FakeSnapshots : ISnapshotProvider
{
    public Snapshot? Current { get; set; } = Samples.Snapshot();
}

/// <summary>Keeps what the server logs, with the text of the exceptions.</summary>
internal sealed class LogLines : ILoggerProvider
{
    private readonly List<(LogLevel Level, string Text)> _lines = [];

    public (LogLevel Level, string Text)[] Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public void Clear()
    {
        lock (_lines)
        {
            _lines.Clear();
            _lines.TrimExcess();
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose() { }

    private sealed class Logger(LogLines owner) : ILogger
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
        )
        {
            lock (owner._lines)
            {
                owner._lines.Add((logLevel, $"{formatter(state, exception)} {exception}"));
            }
        }
    }
}
