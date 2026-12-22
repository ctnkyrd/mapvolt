using System.Buffers;
using Mapvolt.Core;
using Mapvolt.Render;
using static Mapvolt.Engine.Tests.World;

namespace Mapvolt.Engine.Tests;

/// <summary>
/// The projection finds a line or polygon near a pole and knows only the reason. The Engine knows the layer and the
/// map, so it writes the text that the client reads.
/// </summary>
public sealed class PoleTextTests
{
    private const string Reason = "a line or polygon in this area reaches within 1 degree of a pole, or goes around it";
    private const string Name = "buz-örtüsü";

    private static readonly Crs _polar = FakeProjection.Degrees with { Id = "FAKE:polar" };
    private static readonly CompiledStyle _style = Style(Rule(new Rgba(200, 40, 40, 255)));
    private static readonly MapLayer _lakes = Layer("lakes", _style);
    private static readonly MapLayer _ice = Titled(Layer(Name, _style, crs: _polar));

    private static MapLayer Titled(MapLayer layer) =>
        layer with
        {
            Layer = layer.Layer with { Definition = layer.Layer.Definition with { Title = "Ice sheet" } },
        };

    private static MapvoltException Pole() => new(ErrorKind.InvalidParameter, Reason);

    /// <summary>Three chunks of lakes and three of ice, so lakes has as many rows and is drawn before.</summary>
    private static World Create(IRasterizer? rasterizer = null, IImageEncoder? encoder = null)
    {
        // The map is a heavy one when the ice comes. Waiting is not the subject, so nobody is refused for it.
        var rules = new MapRules { HeavyRows = 40, Patience = TimeSpan.FromSeconds(20) };
        var world = new World(slots: 2, rules: rules, encoder: encoder, rasterizer: rasterizer);
        world.Source.ChunkRows = 20;
        world.Source["lakes"] = Parcels(60);
        world.Source[Name] = Parcels(60, seed: 2, extent: 0.002, size: 0.0001);
        return world;
    }

    /// <summary>Throws at this chunk of the ice, counted from 1.</summary>
    private static void FailAt(World world, int chunk, Exception error)
    {
        var chunks = 0;
        world.Projection.OnPixels = from =>
        {
            if (from.Id == _polar.Id && ++chunks == chunk)
            {
                throw error;
            }
        };
    }

    /// <summary>The table is never in the system of the map, so only the map decides about the sentence.</summary>
    [Theory]
    [InlineData("EPSG:4326", 1, true)]
    [InlineData("EPSG:4326", 3, true)]
    [InlineData("CRS:84", 1, true)]
    [InlineData("EPSG:3857", 1, false)]
    [InlineData("EPSG:3857", 3, false)]
    public async Task The_text_names_the_layer_and_offers_EPSG_3857_only_to_another_map(
        string crs,
        int chunk,
        bool isOffered
    )
    {
        using var world = Create();
        var reason = Pole();
        FailAt(world, chunk, reason);
        var request = Request(256, 256, _lakes, _ice);
        request = request with { View = request.View with { Crs = request.View.Crs with { Id = crs } } };

        var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(request));

        var offer = isOffered ? "A map in EPSG:3857 helps only if the whole shape is that close to the pole. " : "";
        Assert.Equal(
            $"Layer {Name} cannot be drawn completely: {Reason}. {offer}"
                + "Leave this layer out or look at an area away from the pole. Ask the operator to check the log.",
            error.Message
        );
        Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
        Assert.Same(reason, error.InnerException); // the log needs it
        world.AssertIdle();
    }

    /// <summary>The same kind from another place says something else, and so does another error of the projection.</summary>
    [Theory]
    [InlineData("plan", ErrorKind.InvalidParameter)]
    [InlineData("read", ErrorKind.InvalidParameter)]
    [InlineData("decode", ErrorKind.InvalidParameter)]
    [InlineData("begin", ErrorKind.InvalidParameter)]
    [InlineData("encode", ErrorKind.InvalidParameter)]
    [InlineData("project", ErrorKind.LimitReached)]
    [InlineData("project", ErrorKind.Busy)]
    [InlineData("project", null)]
    public async Task Every_other_error_stays_as_it_is(string place, ErrorKind? kind)
    {
        Exception expected = kind is { } known
            ? new MapvoltException(known, "Another reason.")
            : new InvalidOperationException("A mistake of the program.");
        var broken = new Broken(expected);
        using var world = Create(place == "begin" ? broken : null, place == "encode" ? broken : null);
        switch (place)
        {
            case "plan":
                world.Projection.OnTransform = _ => throw expected;
                break;
            case "read":
                world.Source.BeforeChunk = (chunks, _) => chunks == 4 ? throw expected : ValueTask.CompletedTask;
                break;
            case "decode":
                world.Source.BeforeDecode = () => throw expected;
                break;
            case "project":
                FailAt(world, 2, expected);
                break;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => world.BytesAsync(Request(256, 256, _lakes, _ice)));

        Assert.Same(expected, error);
        world.AssertIdle();
    }

    /// <summary>Half of the maps have the layer near the pole. None of them becomes a picture, and no other map changes.</summary>
    [Fact]
    public async Task A_map_near_a_pole_ends_as_a_whole_and_hurts_no_other()
    {
        var encoder = new Counting();
        using var world = Create(encoder: encoder);
        var expected = await world.BytesAsync(Request(256, 256, _lakes));
        FailAlways();
        var ended = 0;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = 8,
            CancellationToken = TestContext.Current.CancellationToken,
        };

        await Parallel.ForEachAsync(Enumerable.Range(0, 200), options, async (i, _) =>
        {
            if (i % 2 == 0)
            {
                Assert.Equal(expected, await world.BytesAsync(Request(256, 256, _lakes)));
                return;
            }
            // Below, between and above layers that can be drawn.
            MapLayer[] layers = (i % 3) switch
            {
                0 => [_ice, _lakes],
                1 => [_lakes, _ice, _lakes],
                _ => [_lakes, _ice],
            };
            var error = await Assert.ThrowsAsync<MapvoltException>(() => world.BytesAsync(Request(256, 256, layers)));
            Assert.StartsWith($"Layer {Name} cannot be drawn completely: ", error.Message, StringComparison.Ordinal);
            Interlocked.Increment(ref ended);
        });

        Assert.Equal(100, ended);
        Assert.Equal(1 + 100, encoder.Pictures);
        world.AssertIdle();

        void FailAlways() =>
            world.Projection.OnPixels = from =>
            {
                if (from.Id == _polar.Id)
                {
                    throw Pole();
                }
            };
    }

    private sealed class Broken(Exception error) : IRasterizer, IImageEncoder
    {
        public string ContentType => "test/raw";

        public ILayerPainter Begin(
            ICpuSlot slot,
            Picture map,
            CompiledStyle style,
            bool overlap,
            IMemoryLease memory
        ) => throw error;

        public void Encode(Picture picture, bool opaque, IBufferWriter<byte> output) => throw error;
    }

    private sealed class Counting : IImageEncoder
    {
        private readonly RawEncoder _inner = new();
        private int _pictures;

        public int Pictures => _pictures;

        public string ContentType => _inner.ContentType;

        public void Encode(Picture picture, bool opaque, IBufferWriter<byte> output)
        {
            Interlocked.Increment(ref _pictures);
            _inner.Encode(picture, opaque, output);
        }
    }
}
