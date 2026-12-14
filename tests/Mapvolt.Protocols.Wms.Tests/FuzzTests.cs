using System.Text;
using System.Xml.Linq;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Foreign input never ends in anything but a request or an error of ours.</summary>
public sealed class FuzzTests
{
    private const int Seed = 20261213;
    private const int Rounds = 100_000;

    private static readonly string[] _pieces =
    [
        "&",
        "=",
        ",",
        ",,,,",
        "%",
        "%2C",
        "%00",
        "%ED%A0%80",
        "%F0%9F%97%BA",
        "%zz",
        "+",
        "?",
        "#",
        ";",
        " ",
        "\0",
        "\uD83D",
        "\uFFFE",
        "İ",
        "ı",
        "<x>",
        "&amp;",
        "NaN",
        "-Infinity",
        "1e400",
        "1e-400",
        "-0",
        "0x",
        "0xFFFFFF",
        "1e300",
        "1e-9",
        "3200000.0000000005",
        "BBOX=3200000,4800000,3200000.0000000005,4800000.000000001",
        "4096",
        "4097",
        "2147483648",
        "99999999999999999999",
        "EPSG:3857",
        "EPSG:",
        "CRS:84",
        "default",
        "parcels",
        "roads",
        "1.1.1",
        "1.3.0",
        "LAYERS=",
        "&STYLES=",
        "&BBOX=",
        "&SRS=",
        "&CRS=",
        "&WIDTH=",
        "&VERSION=",
        "&BGCOLOR=",
        "&TRANSPARENT=",
        "&FORMAT=",
        "image/png",
    ];

    [Fact]
    public void Random_and_mutated_queries_give_a_request_or_our_own_error()
    {
        var random = new Random(Seed);
        var reader = new GetMapReader();
        var snapshot = Samples.WithCrs(Samples.Snapshot(), FakeProjection.Mercator, FakeProjection.Tm30);
        var (requests, errors) = (0, 0);

        for (var i = 0; i < Rounds; i++)
        {
            var query = i % 10 == 0 ? Noise(random) : Mutate(random);
            var parameters = WmsParameters.Read(query);
            try
            {
                parameters.Check();
                var map = reader.Read(parameters, snapshot, 4096);
                requests++;

                Assert.InRange(map.Layers.Length, 1, GetMapReader.LayerLimit);
                Assert.InRange(map.View.Size.Width, 1, 4096);
                Assert.InRange(map.View.Size.Height, 1, 4096);
                var box = map.View.Box;
                Assert.True(box.MaxX > box.MinX && box.MaxY > box.MinY, query);
                Assert.True(double.IsFinite(box.MaxX - box.MinX) && double.IsFinite(box.MaxY - box.MinY), query);
                Assert.True(double.IsFinite(map.ScaleDenominator) && map.ScaleDenominator > 0, query);
                // Both CRSs of this test count in metres.
                Assert.True((box.MaxX - box.MinX) / map.View.Size.Width > 0.00000999, query);
                Assert.True((box.MaxY - box.MinY) / map.View.Size.Height > 0.00000999, query);
            }
            catch (MapvoltException error)
            {
                errors++;
                Assert.True(error.Message.Length is > 20 and < 400, error.Message);
                var code = ServiceExceptionReport.Code(error.Kind, parameters.ErrorForm);
                var report = ServiceExceptionReport.Write(parameters.ErrorForm, code, error.Message);
                Assert.Equal(error.Message, XDocument.Load(new MemoryStream(report)).Root!.Value);
            }
        }

        // Both ways must really have been taken, or the test says nothing.
        Assert.InRange(requests, Rounds / 50, Rounds);
        Assert.InRange(errors, Rounds / 4, Rounds);
    }

    private static string Noise(Random random)
    {
        var text = new StringBuilder();
        for (var n = random.Next(60); n > 0; n--)
        {
            _ = random.Next(3) == 0 ? text.Append((char)random.Next(char.MaxValue + 1)) : text.Append(Piece(random));
        }
        return text.ToString();
    }

    private static string Mutate(Random random)
    {
        var text = new StringBuilder(random.Next(2) == 0 ? Samples.Map130 : Samples.Map111);
        for (var n = random.Next(1, 5); n > 0; n--)
        {
            var at = random.Next(text.Length);
            switch (random.Next(5))
            {
                case 0:
                    text.Remove(at, Math.Min(random.Next(1, 12), text.Length - at));
                    break;
                case 1:
                    text.Insert(at, Piece(random));
                    break;
                case 2:
                    text[at] = (char)random.Next(128);
                    break;
                case 3:
                    text.Append('&').Append(text.ToString(at, Math.Min(30, text.Length - at)));
                    break;
                default:
                    text[at] = (char)('0' + random.Next(10));
                    break;
            }
            if (text.Length == 0)
            {
                break;
            }
        }
        return text.ToString();
    }

    private static string Piece(Random random) => _pieces[random.Next(_pieces.Length)];
}
