using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>Pages of the table "a" from a fake source, with real slots and real memory.</summary>
internal sealed class Pages : IDisposable
{
    /// <summary>Nothing that works needs so long, also on a slow machine. Only a broken run gets there.</summary>
    public static readonly TimeSpan Long = TimeSpan.FromMinutes(2);

    private readonly FeatureReader _reader;

    public Pages(int slots = 4, long container = 1L << 30, FeatureRules? rules = null)
    {
        World = new World(slots, container);
        rules ??= new FeatureRules { Patience = Long };
        _reader = new FeatureReader(World, World.Projection, World.Budget, World.Slots, rules);
    }

    public World World { get; }
    public FakeSource Source => World.Source;
    public FeatureReader Reader => _reader;
    public LimitSettings Limits { get; set; } = Scene.Limits(Long.TotalSeconds);
    public long Share => World.Budget.ShareSize(MemoryShare.Features);
    public long Held => World.Budget.BytesHeld(MemoryShare.Features);

    /// <summary>The slots are taken and others stand in line as well.</summary>
    public Task<CpuSlots.SlotRental> RentSlotAsync() => World.Slots.RentAsync(Long, begins: false, default).AsTask();

    /// <summary>Somebody else leaves only this much of the share.</summary>
    public IDisposable LeaveFree(long bytes) =>
        World.Budget.TryOpen(MemoryShare.Features, Share - Held - bytes)
        ?? throw new InvalidOperationException("The share is used already.");

    public static CompiledLayer Layer(params string[] key)
    {
        var layer = World.Layer("a", Style()).Layer;
        return layer with { Facts = layer.Facts with { Key = [.. key] } };
    }

    /// <summary>Keys 1, 2, 3 and on, each with a point at (key, -key).</summary>
    public static Row[] Points(int count) => [.. Enumerable.Range(1, count).Select(i => Point(i))];

    public static Row Point(int key) =>
        new((UInt128)key, 0, GeometryKind.Point, key, -key) { Values = [key.ToString(CultureInfo.InvariantCulture)] };

    public static FeatureRequest Request(int count, long start = 0, Crs? crs = null, CompiledLayer? layer = null) =>
        new(layer ?? Layer("id"), null, null, count, start, [], crs ?? FakeProjection.Metres);

    public Task<FeaturePage> ReadAsync(
        FeatureRequest request,
        IFeatureWriter? writer = null,
        CancellationToken? client = null
    ) =>
        _reader
            .ReadAsync(request, writer ?? new PageWriter(), Limits, client ?? TestContext.Current.CancellationToken)
            .AsTask();

    /// <summary>The text that a client gets. Returns the page.</summary>
    public static async Task<string> TextAsync(FeaturePage page)
    {
        using (page)
        {
            var client = new Client();
            await page.CopyToAsync(client, TestContext.Current.CancellationToken);
            Assert.Equal(page.Length, client.Bytes.Length);
            return Encoding.UTF8.GetString(client.Bytes);
        }
    }

    public async Task<string> TextAsync(FeatureRequest request, IFeatureWriter? writer = null) =>
        await TextAsync(await ReadAsync(request, writer));

    /// <summary>The page ends with this error and leaves nothing behind.</summary>
    public async Task<T> ErrorAsync<T>(FeatureRequest request, IFeatureWriter? writer = null)
        where T : Exception
    {
        var error = await Assert.ThrowsAnyAsync<T>(() => ReadAsync(request, writer));
        World.AssertIdle();
        return error;
    }

    /// <summary>Refused because of others, with the cause for the log.</summary>
    public static void AssertRefused(MapvoltException error)
    {
        Assert.Equal((ErrorKind.Busy, "The server is busy."), (error.Kind, error.Message));
        Assert.IsType<string>(error.Data["cause"]);
    }

    public void Dispose() => World.Dispose();
}

/// <summary>
/// Writes one line per row, "head 2 True" before them and "end True" after them. It checks what the contract promises
/// to every writer.
/// </summary>
internal sealed class PageWriter : IFeatureWriter
{
    private int _inside;

    /// <summary>They run inside the call, before anything is written.</summary>
    public Action<IBufferWriter<byte>>? OnBatch { get; init; }
    public Action<IBufferWriter<byte>>? OnEnd { get; init; }
    public Action<IBufferWriter<byte>>? OnHead { get; init; }

    /// <summary>The number of rows of each batch, then "end" and "head".</summary>
    public List<string> Calls { get; } = [];

    /// <summary>One entry per shape: the first value of its row, its kind, and the numbers given for the answer.</summary>
    public List<(string Key, GeometryKind Kind, double[] Xy)> Shapes { get; } = [];

    /// <summary>The numbers of the decoder for all batches.</summary>
    public List<double> Stored { get; } = [];

    public string ContentType => "test/page";

    public void WriteBatch(
        RawChunk rows,
        int count,
        GeometryBatch shapes,
        ReadOnlySpan<double> xy,
        IBufferWriter<byte> body
    ) => Call(count.ToString(CultureInfo.InvariantCulture), OnBatch, body, xy, numbers =>
        {
            Assert.InRange(count, 1, rows.Count);
            var written = new bool[count];
            var last = 0;
            for (var shape = 0; shape < shapes.FeatureCount; shape++)
            {
                var row = shapes.SourceRow[shape];
                Assert.InRange(row, last, rows.Count - 1);
                last = row;
                if (row < count)
                {
                    written[row] = true;
                    var (from, to) = (First(shapes, shape), First(shapes, shape + 1));
                    Shapes.Add(
                        (Text(rows, row), shapes.Kinds[shape], numbers.AsSpan()[(2 * from)..(2 * to)].ToArray())
                    );
                    Stored.AddRange(shapes.Xy[(2 * from)..(2 * to)]);
                }
            }
            Assert.DoesNotContain(false, written);
            for (var row = 0; row < count; row++)
            {
                Write(body, Text(rows, row) + "\n");
            }
        });

    public void WriteEnd(bool more, IBufferWriter<byte> end) =>
        Call("end", OnEnd, end, [], _ => Write(end, $"end {more}\n"));

    public void WriteHead(int returned, bool more, IBufferWriter<byte> start) =>
        Call("head", OnHead, start, [], _ => Write(start, $"head {returned} {more}\n"));

    /// <summary>Writes this many bytes in the steps that every writer must use.</summary>
    public static void Fill(IBufferWriter<byte> output, long bytes)
    {
        for (var left = bytes; left > 0; )
        {
            var size = (int)Math.Min(4_096, left);
            output.GetSpan(size)[..size].Fill((byte)'.');
            output.Advance(size);
            left -= size;
        }
    }

    private static int First(GeometryBatch shapes, int shape) =>
        shapes.FirstVertex[shapes.FirstRing[shapes.FirstPart[shape]]];

    private static string Text(RawChunk rows, int row) =>
        rows.TryValue(row, 0, out var text) ? Encoding.UTF8.GetString(text) : "NULL";

    private static void Write(IBufferWriter<byte> output, string text) => output.Write(Encoding.UTF8.GetBytes(text));

    private void Call(
        string name,
        Action<IBufferWriter<byte>>? before,
        IBufferWriter<byte> output,
        ReadOnlySpan<double> xy,
        Action<double[]> write
    )
    {
        Assert.Equal(1, Interlocked.Increment(ref _inside)); // never two at once
        Calls.Add(name);
        before?.Invoke(output);
        write(xy.ToArray());
        Interlocked.Decrement(ref _inside);
    }
}
