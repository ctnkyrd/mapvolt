using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>A GetMap request as a list of parameters. Every change gives a new request.</summary>
public sealed class MapQuery
{
    private readonly (string Name, string Value)[] _parameters;

    private MapQuery((string, string)[] parameters) => _parameters = parameters;

    /// <summary>The box in which one unit of the map is one pixel of 256 x 256 (see seed.sql).</summary>
    public const string HomeBox = "3600000,4800000,3600256,4800256";

    /// <summary>WMS 1.3.0, home box, 256 x 256 pixels, default styles.</summary>
    public static MapQuery Of(params string[] layers) =>
        new([
            ("SERVICE", "WMS"),
            ("VERSION", "1.3.0"),
            ("REQUEST", "GetMap"),
            ("LAYERS", string.Join(',', layers)),
            ("STYLES", ""),
            ("CRS", "EPSG:3857"),
            ("BBOX", HomeBox),
            ("WIDTH", "256"),
            ("HEIGHT", "256"),
            ("FORMAT", "image/png"),
        ]);

    /// <summary>The same request in WMS 1.1.1, as Leaflet sends it.</summary>
    public MapQuery AsVersion111() => With("VERSION", "1.1.1").Without("CRS").With("SRS", "EPSG:3857");

    public MapQuery With(string name, string value) =>
        _parameters.Any(p => p.Name == name)
            ? new([.. _parameters.Select(p => p.Name == name ? (name, value) : p)])
            : Add(name, value);

    /// <summary>Adds a parameter, also if it is there already.</summary>
    public MapQuery Add(string name, string value) => new([.. _parameters, (name, value)]);

    public MapQuery Without(string name) => new([.. _parameters.Where(p => p.Name != name)]);

    public MapQuery Size(int width, int height) => With("WIDTH", Text(width)).With("HEIGHT", Text(height));

    public MapQuery Box(double west, double south, double east, double north) =>
        With("BBOX", $"{Text(west)},{Text(south)},{Text(east)},{Text(north)}");

    public MapQuery NamesInLowerCase() => new([.. _parameters.Select(p => (p.Name.ToLowerInvariant(), p.Value))]);

    public override string ToString() =>
        "/wms?" + string.Join('&', _parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));

    private static string Text(double number) => number.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>An error as the client sees it.</summary>
public sealed record WmsError(HttpStatusCode Status, string? Code, string Text, TimeSpan? RetryAfter);

public static partial class Wms
{
    public static readonly XNamespace Namespace = "http://www.opengis.net/wms";
    public static readonly XNamespace ErrorNamespace = "http://www.opengis.net/ogc";
    public static readonly XNamespace Link = "http://www.w3.org/1999/xlink";

    public static async Task<byte[]> GetMapFileAsync(this TestServer server, MapQuery query)
    {
        using var answer = await server.Client.GetAsync(query.ToString(), TestContext.Current.CancellationToken);
        return await ReadMapAsync(answer);
    }

    public static async Task<Png> GetMapAsync(this TestServer server, MapQuery query) =>
        Png.Decode(await server.GetMapFileAsync(query));

    /// <summary>
    /// The first picture after a source has returned. Until the server has asked the source again, its maps may be
    /// refused with 503; that answer means "not yet", every other one ends the wait.
    /// </summary>
    public static async Task<Png> UntilMapAsync(this TestServer server, MapQuery query, TimeSpan limit)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            using var answer = await server.Client.GetAsync(query.ToString(), TestContext.Current.CancellationToken);
            if (answer.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                return Png.Decode(await ReadMapAsync(answer));
            }
            Assert.True(watch.Elapsed < limit, $"No map after {watch.Elapsed}, although the source answers again.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    public static async Task<byte[]> ReadMapAsync(HttpResponseMessage answer)
    {
        var type = answer.Content.Headers.ContentType?.MediaType;
        if (answer.StatusCode != HttpStatusCode.OK || type != "image/png")
        {
            var body = await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Fail($"Expected a picture, got {(int)answer.StatusCode} {type}: {body}");
        }
        return await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Reads XML from its bytes, so the encoding counts. An external DTD is kept as a name and never fetched.</summary>
    public static async Task<XDocument> ReadDocumentAsync(HttpResponseMessage answer)
    {
        var bytes = await answer.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(bytes), settings);
        return XDocument.Load(reader);
    }

    /// <summary>
    /// Reads an error and checks what section 13 asks of every one: XML, not to be stored, a text for the user, and
    /// nothing from inside the server.
    /// </summary>
    public static async Task<WmsError> GetErrorAsync(this TestServer server, string path)
    {
        using var answer = await server.Client.GetAsync(path, TestContext.Current.CancellationToken);
        return await ReadErrorAsync(answer);
    }

    public static Task<WmsError> GetErrorAsync(this TestServer server, MapQuery query) =>
        server.GetErrorAsync(query.ToString());

    public static async Task<WmsError> ReadErrorAsync(HttpResponseMessage answer)
    {
        var body = await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var type = answer.Content.Headers.ContentType?.MediaType ?? "";
        Assert.True(
            type.Contains("xml", StringComparison.Ordinal),
            $"Expected an error in XML, got {(int)answer.StatusCode} '{type}': {body[..Math.Min(body.Length, 300)]}"
        );
        Assert.True(answer.Headers.CacheControl?.NoStore, "The error has no Cache-Control: no-store.");
        var report = XDocument.Parse(body).Root!;
        Assert.Equal("ServiceExceptionReport", report.Name.LocalName);
        var error = Assert.Single(report.Elements(), e => e.Name.LocalName == "ServiceException");
        AssertNothingFromInside(body);
        Assert.True(error.Value.Trim().Length >= 15, $"The text does not help anybody: '{error.Value}'.");
        return new WmsError(
            answer.StatusCode,
            (string?)error.Attribute("code"),
            error.Value.Trim(),
            answer.Headers.RetryAfter?.Delta
        );
    }

    /// <summary>No connection string, no stack trace, no message of the driver or of PostgreSQL.</summary>
    public static void AssertNothingFromInside(string text)
    {
        var found = Inside().Match(text);
        Assert.False(found.Success, $"The text shows something from inside the server: '{found.Value}' in: {text}");
    }

    [GeneratedRegex(
        @"\b(Host|Server|Username|User ID|Password|Database)\s*=|127\.0\.0\.1|localhost|Npgsql|postgres\b|mapvolt_test"
            + @"|\n\s*at \S+\(|System\.\w+|Microsoft\.\w+|\b(22|42|57|08)[0-9A-Z]{3}:|canceling statement|terminating connection"
            + @"|\bexception\b|failed to connect|connection refused|transport connection|broken pipe|timeout during|relation """,
        RegexOptions.IgnoreCase
    )]
    private static partial Regex Inside();
}
