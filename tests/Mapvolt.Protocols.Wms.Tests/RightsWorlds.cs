using System.Collections.Frozen;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>One layer of a made-up document, with everything that could give it away.</summary>
internal sealed record WorldLayer(LayerDefinition Definition, CompiledStyle[] Styles, LayerExtent? Extent, bool IsLost)
{
    public string Name => Definition.Name;

    /// <summary>The rule of the design, section 3, written a second time and not taken from the product.</summary>
    public bool IsVisibleTo(string? client)
    {
        var rights = new List<LayerRights>();
        foreach (var (who, what) in Definition.Access)
        {
            if (who == "public" || (client is not null && who == client))
            {
                rights.Add(what);
            }
        }
        return Definition.Services is LayerServices.Wms or (LayerServices.Wms | LayerServices.Wfs)
            && rights.Exists(right => right is LayerRights.Map or LayerRights.All);
    }
}

/// <summary>Made-up documents with clients, requests for them, and answers as they are on the wire.</summary>
internal static partial class RightsWorlds
{
    public static readonly string[] Clients = ["alpha", "Alpha", "gölbaşı"];

    // Names that differ in case, in composition, behind the 40 characters that an error text shows, or by one character.
    private static readonly string[] _names =
    [
        "roads",
        "Roads",
        "ROADS",
        "road",
        "roads2",
        "göl",
        "GÖL",
        "ığdır",
        "IĞDIR",
        "İl",
        "il",
        "a",
        "b",
        "c",
        "a b",
        "a+b",
        "x&y",
        "<q>",
        "default",
        "public",
        "alpha",
        "50%",
        "plan/1",
        "city:roads",
        "é",
        "é",
        "thin",
        new string('n', 40),
        new string('n', 41),
        new string('n', 60) + "1",
        new string('n', 60) + "2",
        "l1",
        "l2",
        "l3",
        "l4",
        "l5",
        "l6",
        "l7",
        "l8",
        "l9",
        "\U0001F5FA",
        "city",
        "hidden",
        "nosuch",
    ];
    private static readonly string[] _styles = ["default", "thin", "thick", "night", "gece", "roads", "Thin"];

    public static WorldLayer[] Layers(Random random, int count)
    {
        var names = _names.ToArray();
        random.Shuffle(names);
        var most = random.Next(4); // how many layers everybody sees
        return [.. Enumerable.Range(0, count).Select(i => Layer(random, i < names.Length ? names[i] : $"m{i}", most))];
    }

    private static WorldLayer Layer(Random random, string name, int most)
    {
        var styles = _styles.ToArray();
        random.Shuffle(styles);
        var compiled = styles
            .Take(random.Next(1, 4))
            .Select(style =>
                Samples.Style(style, [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => Range(random))])
            )
            .ToArray();
        Box? box = random.Next(5) switch
        {
            0 => null,
            1 => new Box(30, 40, 30, 40), // one point
            2 => new Box(-180, -90, 180, 90),
            _ => Between(random),
        };
        var basis = Samples.Layer(name, FakeProjection.Wgs84, box, "x");
        var access = new Dictionary<string, LayerRights>();
        if (random.Next(4) < most)
        {
            access["public"] = random.Next(3) switch
            {
                0 => LayerRights.Features,
                1 => LayerRights.Map,
                _ => LayerRights.All,
            };
        }
        foreach (var client in Clients.Where(_ => random.Next(2) == 0))
        {
            access[client] = (LayerRights)random.Next(4);
        }
        var definition = basis.Definition with
        {
            Title = random.Next(3) == 0 ? $"Başlık <{name}> & \u0001" : $"Title of {name}",
            Abstract = random.Next(3) switch
            {
                0 => "",
                1 => $"secret {name}\r\n]]> \U0001F5FA",
                _ => new string('ş', random.Next(1, 3000)),
            },
            Services = random.Next(6) switch
            {
                0 => LayerServices.Wfs,
                1 => LayerServices.Wms,
                _ => LayerServices.Wms | LayerServices.Wfs,
            },
            Access = access.ToFrozenDictionary(StringComparer.Ordinal),
        };
        var lost = random.Next(4) == 0;
        var extent = Samples.ExtentOf(basis.Facts, FakeProjection.Mercator, FakeProjection.Tm30, FakeProjection.Wgs84);
        // A layer outside the area of use of a CRS has no box there.
        extent = random.Next(4) == 0 ? extent with { Published = [.. extent.Published.Skip(1)] } : extent;
        return new(definition, compiled, lost && random.Next(2) == 0 ? null : extent, lost);
    }

    private static (double, double) Range(Random random) =>
        random.Next(3) switch
        {
            0 => (0, double.PositiveInfinity),
            1 => (random.Next(0, 5) * 1000, 5000 + random.Next(1, 90000) + 0.5),
            _ => (random.Next(1, 9000), double.PositiveInfinity),
        };

    private static Box Between(Random random)
    {
        var (x, y) = (random.NextDouble() * 300 - 170, random.NextDouble() * 150 - 80);
        return new Box(x, y, x + random.NextDouble() * 10, y + random.NextDouble() * 5);
    }

    /// <param name="clients">Null: a document without clients, in which every layer is public.</param>
    public static Snapshot Snapshot(IReadOnlyList<WorldLayer> layers, string[]? clients, bool hasAddress = false)
    {
        var all = new Dictionary<string, LayerRights> { ["public"] = LayerRights.All }.ToFrozenDictionary();
        LayerDefinition Definition(WorldLayer layer) =>
            clients is null ? layer.Definition with { Access = all } : layer.Definition;
        var drawn = layers
            .Where(layer => !layer.IsLost)
            .Select(layer =>
                Samples.Layer(layer.Name, FakeProjection.Wgs84, null, "x") with
                {
                    Definition = Definition(layer),
                    Styles = [.. layer.Styles],
                    Extent = layer.Extent!,
                }
            )
            .ToArray();
        var empty = Samples.Snapshot(Samples.Server(publicUrl: hasAddress ? "https://maps.example.org/gis" : null));
        return empty with
        {
            PublishedCrs = [FakeProjection.Mercator, FakeProjection.Tm30, FakeProjection.Wgs84],
            InOrder = [.. drawn],
            Layers = drawn.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal),
            Unavailable =
            [
                .. layers
                    .Select((layer, i) => (layer, i))
                    .Where(part => part.layer.IsLost)
                    .Select(part => new UnavailableLayer(
                        part.i,
                        Definition(part.layer),
                        [.. part.layer.Styles],
                        part.layer.Extent,
                        $"Reason of {part.layer.Name}."
                    )),
            ],
            Clients = clients is null ? [] : clients.ToFrozenSet(StringComparer.Ordinal),
        };
    }

    /// <summary>Any request: other orders, other cases of names, vendor parameters, lists up to and above the limit.</summary>
    /// <param name="must">If it is not empty: one of these names is in the list.</param>
    public static string Request(Random random, string[] names, string[] must)
    {
        var version = random.Next(20) == 0 ? "1.1.0" : random.GetItems(["1.3.0", "1.1.1"], 1)[0];
        var count = random.Next(16) switch
        {
            0 => 49,
            1 => 50,
            2 => 51,
            3 => random.Next(5, 49),
            _ => random.Next(1, 5),
        };
        var pool = names.Append("missing").Append("Title of roads").Append("group").ToArray();
        var layers = random.GetItems(pool, count);
        if (random.Next(2) == 0)
        {
            // A long list that is good but for one name, so that the place of the name matters.
            layers = [.. Enumerable.Repeat(random.GetItems(names, 1)[0], count)];
        }
        if (must.Length > 0)
        {
            layers[
                random.Next(3) switch
                {
                    0 => 0,
                    1 => count - 1,
                    _ => random.Next(count),
                }
            ] = random.GetItems(must, 1)[0];
        }
        var styles = random.Next(8) switch
        {
            0 => "",
            1 => string.Join(',', random.GetItems([.. _styles, "", ""], count)),
            2 => new string(',', count - 1),
            3 => string.Join(',', random.GetItems([.. _styles, "", ""], Math.Max(1, count + random.Next(-1, 2)))),
            // Mostly the default, so that the answer often depends on a later name.
            _ => string.Join(',', layers.Select(_ => random.Next(6) == 0 ? random.GetItems(_styles, 1)[0] : "")),
        };
        var box = version == "1.3.0" && random.Next(3) == 0 ? "36,26,42,45" : "3200000,4800000,3201000,4800500";
        var crs = box[0] == '3' && box[1] == '6' ? "EPSG:4326" : "EPSG:3857";
        var parts = new List<(string Name, string Value)>
        {
            ("SERVICE", "WMS"),
            ("VERSION", version),
            ("REQUEST", random.Next(25) == 0 ? "GetFeatureInfo" : "GetMap"),
            ("LAYERS", string.Join(',', layers)),
            ("STYLES", styles),
            (version == "1.3.0" ? "CRS" : "SRS", crs),
            ("BBOX", box),
            ("WIDTH", "400"),
            ("HEIGHT", "200"),
            ("FORMAT", "image/png"),
        };
        string[] foreign =
        [
            "QUERY_LAYERS",
            "LAYER",
            "STYLE",
            "SLD",
            "SLD_BODY",
            "CQL_FILTER",
            "FEATUREID",
            "VIEWPARAMS",
            "TILED",
            "EXCEPTIONS",
            "TIME",
            "ELEVATION",
            "key",
            "client",
            "access",
            "map",
            "typeName",
            "DPI",
            "BUFFER",
            "ENV",
        ];
        for (var i = random.Next(4); i > 0; i--)
        {
            parts.Add((random.GetItems(foreign, 1)[0], random.GetItems(pool, 1)[0]));
        }
        if (random.Next(8) == 0)
        {
            var i = random.Next(parts.Count);
            var wrong = random.GetItems(["", "0", "-1", "NaN", "red", "1e400", "EPSG:9999", ",", "%", "İ"], 1)[0];
            parts[i] = (parts[i].Name, wrong);
        }
        if (random.Next(25) == 0)
        {
            parts.RemoveAt(random.Next(parts.Count));
        }
        if (random.Next(10) == 0)
        {
            parts.Add(random.GetItems([.. parts], 1)[0]);
        }
        if (random.Next(12) == 0)
        {
            parts.Add(("LAYERS", random.GetItems(pool, 1)[0]));
        }
        var order = parts.ToArray();
        random.Shuffle(order);
        return string.Join(
            '&',
            order.Select(part =>
                (random.Next(3) == 0 ? part.Name.ToLowerInvariant() : part.Name) + "=" + Encode(random, part.Value)
            )
        );
    }

    /// <summary>What has to be encoded, and now and then also what has not.</summary>
    private static string Encode(Random random, string value)
    {
        var text = new StringBuilder();
        var more = random.Next(4) == 0;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var isPlain = char.IsAsciiLetterOrDigit((char)b) || (char)b is ',' or '.' or ':' or '-' or '/';
            text.Append(isPlain && !(more && random.Next(3) == 0) ? ((char)b).ToString() : $"%{b:X2}");
        }
        return text.ToString();
    }

    public static string Capabilities(Random random) =>
        random.GetItems(
            [
                "REQUEST=GetCapabilities",
                "SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0",
                "version=1.1.1&request=getcapabilities&service=wms",
                "REQUEST=capabilities&WMTVER=1.0.0",
                "REQUEST=GetCapabilities&VERSION=1.1.1&FORMAT=text/xml",
                "REQUEST=GetCapabilities&VERSION=1.1.0&LAYERS=roads&namespace=city",
                "REQUEST=GetCapabilities&VERSION=9&UPDATESEQUENCE=17",
            ],
            1
        )[0];

    /// <summary>Numbers of time are taken out, everything else stays: the order and the case of the headers too.</summary>
    public static string WithoutTimes(string head) =>
        Times().Replace(Dates().Replace(head, "Date: a time"), "parse;dur=a time");

    [GeneratedRegex("Date: [^\r]+")]
    private static partial Regex Dates();

    [GeneratedRegex("parse;dur=[0-9.]+")]
    private static partial Regex Times();
}

/// <summary>One connection that stays open. A wrong length breaks the next answer, so nothing has to look for it.</summary>
internal sealed class Wire : IDisposable
{
    private readonly TcpClient _client = new();
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    public static async Task<Wire> OpenAsync(Uri address)
    {
        var wire = new Wire();
        await wire._client.ConnectAsync(address.Host, address.Port, TestContext.Current.CancellationToken);
        return wire;
    }

    /// <summary>Status, headers and body, byte for byte as Latin-1, without times.</summary>
    public async Task<string> AskAsync(string query, string? client = null, bool head = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var request =
            $"{(head ? "HEAD" : "GET")} /wms?{query} HTTP/1.1\r\nHost: maps.example.org\r\n"
            + (client is null ? "\r\n" : $"Test-Client: {client}\r\n\r\n");
        await _client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(request), ct);
        var start = new StringBuilder();
        while (!start.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            start.Append((char)await NextAsync(ct));
        }
        var headers = start.ToString();
        const string Name = "Content-Length: ";
        var at = headers.IndexOf(Name, StringComparison.Ordinal);
        Assert.True(at >= 0, $"No length:\n{headers}");
        var line = headers[(at + Name.Length)..];
        var length = int.Parse(line[..line.IndexOf('\r')], CultureInfo.InvariantCulture);
        var body = new byte[head ? 0 : length];
        for (var i = 0; i < body.Length; i++)
        {
            body[i] = _start < _end ? _buffer[_start++] : await NextAsync(ct);
        }
        return RightsWorlds.WithoutTimes(headers) + Encoding.Latin1.GetString(body);
    }

    private async ValueTask<byte> NextAsync(CancellationToken ct)
    {
        if (_start == _end)
        {
            (_start, _end) = (0, await _client.GetStream().ReadAsync(_buffer, ct));
            Assert.True(_end > 0, "The server closed the connection.");
        }
        return _buffer[_start++];
    }

    public void Dispose() => _client.Dispose();
}
