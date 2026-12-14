using System.Diagnostics;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>The decoders on bytes alone. No database: these run everywhere.</summary>
public sealed class DecoderTests(ITestOutputHelper output) : IAsyncDisposable
{
    // Written by PostGIS 3.7: ST_AsTWKB with ids, boxes, sizes, Z and M, and ST_AsBinary / ST_AsEWKB in both orders.
    private static readonly string[] _twkb =
    [
        "01000204", // POINT(1 2)
        "0110", // POINT EMPTY
        "470001430001040000c801c80100c701c70100", // not a valid type combination, kept as a seed
        "07000301000a0a0200020a0a020201000a0a",
        "0400020a0a0202",
        "0600020001040000020200010100",
        "5100f601c601",
        "13000105059a80c2010003010104020104",
        "0208010302020202020202020202", // LINESTRING Z
    ];

    private static readonly string[] _wkb =
    [
        "0101000000000000000000f03f0000000000000040",
        "00000000013ff00000000000004000000000000000",
        "0101000000000000000000f87f000000000000f87f",
        "0104000000020000000101000000000000000000f03f000000000000f03f0101000000000000000000f87f000000000000f87f",
        "0102000020110f000002000000000000000000f03f000000000000004000000000000008400000000000001040",
        "01ea03000002000000000000000000f03f00000000000000400000000000002240000000000000084000000000000010400000000000002240",
        "010300000001000000040000000000000000000000000000000000000000000000000000000000000000002440000000000000244000000000000024400000000000000000000000000000000000000000",
        "010700000002000000010100000000000000000000400000000000000840010200000002000000000000000000f03f000000000000004000000000000008400000000000001040",
    ];

    private readonly PostGisSources _sources = ReaderDatabase.Sources(connection: "Host=nowhere");
    private readonly TestLease _lease = new();

    private IVectorSource Source => _sources.Get("city");

    public async ValueTask DisposeAsync()
    {
        _lease.Dispose();
        await _sources.DisposeAsync();
    }

    private List<Layers.Shape> Decode(GeometryEncoding encoding, string hex, out int skipped)
    {
        using var chunk = TestChunk.Of(encoding, Convert.FromHexString(hex));
        var result = Source.Decode(chunk, _lease);
        using (result.Batch)
        {
            skipped = result.SkippedRows;
            return [.. Layers.Copy(chunk, result.Batch)];
        }
    }

    [Theory]
    [InlineData("0101000000000000000000F03F0000000000000040")] // little endian
    [InlineData("00000000013FF00000000000004000000000000000")] // big endian
    [InlineData("0101000020110F0000000000000000F03F0000000000000040")] // EWKB with SRID
    [InlineData("01E9030000000000000000F03F00000000000000400000000000002240")] // ISO Z
    [InlineData("0101000080000000000000F03F00000000000000400000000000002240")] // EWKB Z
    [InlineData("01B90B0000000000000000F03F000000000000004000000000000022400000000000002240")] // ISO ZM
    public void Every_form_of_a_WKB_point_gives_the_same_point(string hex)
    {
        var shape = Assert.Single(Decode(GeometryEncoding.Wkb, hex, out _));

        Assert.Equal(GeometryKind.Point, shape.Kind);
        Assert.Equal([1, 2], shape.Parts[0][0]);
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(1.0000001e9, 0)]
    [InlineData(0, -9.2e18)]
    public void A_coordinate_that_cannot_be_right_skips_the_row_and_counts_it(double x, double y)
    {
        byte[] bad = [1, 1, 0, 0, 0, .. BitConverter.GetBytes(x), .. BitConverter.GetBytes(y)];
        byte[] good = Convert.FromHexString(_wkb[0]);
        using var chunk = TestChunk.Of(GeometryEncoding.Wkb, good, bad, good);

        var result = Source.Decode(chunk, _lease);

        using var batch = result.Batch;
        Assert.Equal(1, result.SkippedRows);
        Assert.Equal(1, result.FirstSkipped);
        Assert.Equal([0, 2], batch.SourceRow.ToArray());
        Assert.Equal([1, 2, 1, 2], batch.Xy.ToArray());
    }

    [Fact]
    public void The_edge_of_the_range_is_kept()
    {
        byte[] row = [1, 1, 0, 0, 0, .. BitConverter.GetBytes(1e9), .. BitConverter.GetBytes(-1e9)];
        using var chunk = TestChunk.Of(GeometryEncoding.Wkb, row);

        var result = Source.Decode(chunk, _lease);

        using var batch = result.Batch;
        Assert.Equal(0, result.SkippedRows);
        Assert.Equal(-1, result.FirstSkipped);
        Assert.Equal([1e9, -1e9], batch.Xy.ToArray());
    }

    [Theory]
    [InlineData(GeometryEncoding.Wkb, "")]
    [InlineData(GeometryEncoding.Wkb, "0101000000000000000000F87F000000000000F87F")] // POINT EMPTY
    [InlineData(GeometryEncoding.Wkb, "010300000000000000")] // POLYGON EMPTY
    [InlineData(GeometryEncoding.Twkb, "0110")]
    [InlineData(GeometryEncoding.Twkb, "0710")]
    public void Nothing_in_a_row_is_a_feature_without_a_shape(GeometryEncoding encoding, string hex)
    {
        var shape = Assert.Single(Decode(encoding, hex, out var skipped));

        Assert.Equal(GeometryKind.Empty, shape.Kind);
        Assert.Empty(shape.Parts);
        Assert.Equal(0, skipped);
    }

    [Theory]
    [InlineData(GeometryEncoding.Wkb, "01")]
    [InlineData(GeometryEncoding.Wkb, "0101000000000000000000F03F00000000000000")] // one byte short
    [InlineData(GeometryEncoding.Wkb, "0101000000000000000000F03F000000000000004000")] // one byte too long
    [InlineData(GeometryEncoding.Wkb, "0102000000FFFFFFFF")] // four billion points
    [InlineData(GeometryEncoding.Wkb, "0103000000FFFFFF7F")]
    [InlineData(GeometryEncoding.Wkb, "0107000000FFFFFF7F")]
    [InlineData(GeometryEncoding.Wkb, "0108000000000000")] // a curve
    [InlineData(GeometryEncoding.Wkb, "0201000000000000000000F03F0000000000000040")] // no such byte order
    [InlineData(GeometryEncoding.Wkb, "010400000001000000010200000000000000")] // a line in a multipoint
    [InlineData(GeometryEncoding.Twkb, "02")]
    [InlineData(GeometryEncoding.Twkb, "0000")]
    [InlineData(GeometryEncoding.Twkb, "0F00")]
    [InlineData(GeometryEncoding.Twkb, "0200FFFFFFFFFFFFFFFFFF01")] // 2^64 - 1 points
    [InlineData(GeometryEncoding.Twkb, "0200FFFFFFFFFFFFFFFFFFFFFFFF01")] // a number longer than 64 bits
    [InlineData(GeometryEncoding.Twkb, "0300FFFFFFFF0F")]
    [InlineData(GeometryEncoding.Twkb, "0700FFFFFFFF0F")]
    [InlineData(GeometryEncoding.Twkb, "0100020400")]
    public void Damaged_bytes_give_a_defined_error_that_names_the_source(GeometryEncoding encoding, string hex)
    {
        var error = Assert.Throws<MapvoltException>(() => Decode(encoding, hex, out _));

        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Contains("Source city", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, _lease.Blocks);
    }

    [Theory]
    [InlineData(GeometryEncoding.Wkb)]
    [InlineData(GeometryEncoding.Twkb)]
    public void Endless_collections_end(GeometryEncoding encoding)
    {
        byte[] level = encoding == GeometryEncoding.Wkb ? [1, 7, 0, 0, 0, 1, 0, 0, 0] : [7, 0, 1];
        byte[] bytes = [.. Enumerable.Repeat(level, 100_000).SelectMany(part => part)];
        using var chunk = TestChunk.Of(encoding, bytes);

        Assert.Throws<MapvoltException>(() => Source.Decode(chunk, _lease));
    }

    /// <summary>
    /// Changed copies of valid geometries. Each must end in a batch that fits together or in our own error, with
    /// memory in proportion to the input.
    /// </summary>
    [Theory]
    [InlineData(GeometryEncoding.Twkb)]
    [InlineData(GeometryEncoding.Wkb)]
    public void A_million_damaged_geometries_never_leave_the_rules(GeometryEncoding encoding)
    {
        const int rounds = 1_000_000;
        var seeds = (encoding == GeometryEncoding.Twkb ? _twkb : _wkb).Select(Convert.FromHexString).ToArray();
        var random = new Random(encoding == GeometryEncoding.Twkb ? 1 : 2);
        int refused = 0,
            decoded = 0,
            skipped = 0;
        var clock = Stopwatch.StartNew();
        for (var round = 0; round < rounds; round++)
        {
            var bytes = Damage(seeds, random);
            using var chunk = TestChunk.Of(encoding, bytes);
            var before = _lease.Rented;
            try
            {
                var result = Source.Decode(chunk, _lease);
                using var batch = result.Batch;
                Assert.True(_lease.Rented - before <= (bytes.Length * 40) + 200, "more memory than the bytes can need");
                Check(batch);
                decoded++;
                skipped += result.SkippedRows;
            }
            catch (MapvoltException error) when (error.Kind == ErrorKind.SourceUnavailable)
            {
                refused++;
            }

            Assert.Equal(0, _lease.Blocks);
        }

        output.WriteLine(
            $"{encoding}: {rounds} inputs in {clock.Elapsed.TotalSeconds:F1} s, {decoded} decoded ({skipped} skipped), {refused} refused"
        );
        Assert.True(
            decoded > rounds / 50 && refused > rounds / 50,
            "the inputs are too damaged or too clean to test anything"
        );
    }

    private static byte[] Damage(byte[][] seeds, Random random)
    {
        var bytes = seeds[random.Next(seeds.Length)].ToList();
        for (var change = random.Next(1, 4); change > 0; change--)
        {
            var at = random.Next(bytes.Count + 1);
            switch (random.Next(7))
            {
                case 0 when at < bytes.Count:
                    bytes[at] = (byte)random.Next(256);
                    break;
                case 1 when at < bytes.Count:
                    bytes[at] ^= (byte)(1 << random.Next(8));
                    break;
                case 2:
                    bytes.RemoveRange(at, bytes.Count - at);
                    break;
                case 3:
                    bytes.Insert(at, (byte)random.Next(256));
                    break;
                case 4 when at < bytes.Count:
                    bytes.RemoveAt(at);
                    break;
                case 5:
                    bytes.InsertRange(at, seeds[random.Next(seeds.Length)]);
                    break;
                case 6:
                    bytes.InsertRange(at, Enumerable.Repeat((byte)0xFF, random.Next(1, 12)));
                    break;
            }
        }

        return [.. bytes];
    }

    private static void Check(GeometryBatch batch)
    {
        Assert.Equal(batch.FeatureCount, batch.Kinds.Length);
        Rises(batch.FirstPart, batch.FeatureCount, batch.FirstRing.Length - 1);
        Rises(batch.FirstRing, batch.FirstRing.Length - 1, batch.FirstVertex.Length - 1);
        Rises(batch.FirstVertex, batch.FirstVertex.Length - 1, batch.Xy.Length / 2);
        foreach (var value in batch.Xy)
        {
            if (!(Math.Abs(value) <= 1e9))
            {
                Assert.Fail($"{value} came through");
            }
        }
    }

    private static void Rises(ReadOnlySpan<int> positions, int items, int end)
    {
        Assert.Equal(items + 1, positions.Length);
        Assert.Equal(0, positions[0]);
        Assert.Equal(end, positions[^1]);
        for (var i = 1; i < positions.Length; i++)
        {
            if (positions[i] < positions[i - 1])
            {
                Assert.Fail("positions fall");
            }
        }
    }
}
