using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Engine;

namespace Mapvolt.Protocols.Wms;

/// <summary>
/// Turns the parameters of a GetMap into a map request. Every list is measured before it is split.
/// The order of the checks is the order in which a person would repair the request.
/// </summary>
internal sealed class GetMapReader
{
    public const int LayerLimit = 50;
    public const string Png = "image/png";

    // QGIS writes up to 19 significant digits per number, about 100 characters in all.
    private const int LongestBbox = 512;

    // A pixel stands for at least 0.01 mm. No data is finer, and below it positions in pixels grow so large that
    // floating point numbers can no longer count them.
    private const double SmallestPixel = 0.00001;

    // 0.04096 m on 4,096 pixels is the limit itself. A division may end one bit below it.
    private const double Rounding = 1e-9;

    /// <param name="client">A client of the snapshot. Null: nobody, who gets only what is public.</param>
    /// <exception cref="MapvoltException">The request cannot be answered. The text says what to change.</exception>
    public MapRequest Read(WmsParameters parameters, Snapshot snapshot, int pictureSide, string? client = null)
    {
        var version = ReadVersion(parameters);
        var layers = ReadLayers(parameters, snapshot, client, out var unavailable);
        var crs = ReadCrs(parameters, version, version.Offered(snapshot.PublishedCrs));
        var size = new PixelSize(
            ReadSide(parameters, WmsParameter.Width, pictureSide),
            ReadSide(parameters, WmsParameter.Height, pictureSide)
        );
        var box = ReadBox(parameters, crs, version, size);
        CheckFormat(parameters);

        var request = new MapRequest(
            layers,
            new MapView(crs, box, size),
            MapScale.Denominator(crs, box, size.Width),
            ReadTransparent(parameters),
            ReadBackground(parameters)
        );

        // Last: who repeats the request after this answer must not get an error then that was there from the start.
        return unavailable is null
            ? request
            : throw new MapvoltException(
                ErrorKind.SourceUnavailable,
                $"Layer {unavailable.Definition.Name} cannot be drawn now, so no map was drawn. {unavailable.Reason} "
                    + "Try again later, or ask without this layer."
            );
    }

    /// <summary>OGC 06-042, 6.2.4: mandatory in every request but GetCapabilities. A guess could swap the axes.</summary>
    private static WmsVersion ReadVersion(WmsParameters parameters) =>
        parameters.Required(WmsParameter.Version, "VERSION=1.3.0 with CRS, or VERSION=1.1.1 with SRS") switch
        {
            "1.3.0" => WmsVersion.V130,
            "1.1.1" => WmsVersion.V111,
            var other => throw Invalid(
                $"VERSION {RequestText.Quote(other)} is not offered for GetMap. "
                    + "Use VERSION=1.3.0 with CRS, or VERSION=1.1.1 with SRS."
            ),
        };

    /// <param name="unavailable">The first layer of the request that cannot be drawn now. It is not in the result.</param>
    private static ImmutableArray<MapLayer> ReadLayers(
        WmsParameters parameters,
        Snapshot snapshot,
        string? client,
        out UnavailableLayer? unavailable
    )
    {
        unavailable = null;
        var text = parameters.Required(WmsParameter.Layers, "LAYERS=<names from GetCapabilities, separated by commas>");
        var count = text.AsSpan().Count(',') + 1;
        if (count > LayerLimit)
        {
            throw Invalid(
                $"LAYERS names {count} layers. The limit is {LayerLimit}. Ask for fewer layers, or split the map."
            );
        }

        var names = text.Split(',');
        var styles = ReadStyles(parameters, count);
        var layers = ImmutableArray.CreateBuilder<MapLayer>(count);
        for (var i = 0; i < count; i++)
        {
            var name = names[i];
            var style = styles is null ? "" : styles[i];
            // The right comes first: a wrong style or the reason of an outage would prove that a hidden layer exists.
            if (snapshot.Layers.TryGetValue(name, out var layer) && layer.Definition.IsSeenBy(client))
            {
                layers.Add(new MapLayer(layer, FindStyle(layer.Definition, layer.Styles, style)));
            }
            else if (FindUnavailable(snapshot, name) is { } off && off.Definition.IsSeenBy(client))
            {
                if (style.Length > 0)
                {
                    FindStyle(off.Definition, off.Styles, style); // only to refuse a style that does not exist
                }
                unavailable ??= off;
            }
            else if (client is null && snapshot.Clients.Count > 0)
            {
                throw new MapvoltException(
                    ErrorKind.Unauthenticated,
                    $"LAYERS contains {RequestText.Quote(name)}, which is not a public layer of this service. Send an "
                        + "access key as the password of HTTP Basic or as a Bearer token, or use the names listed by "
                        + "GetCapabilities; upper and lower case matter."
                );
            }
            else
            {
                throw new MapvoltException(
                    ErrorKind.UnknownLayer,
                    $"LAYERS contains {RequestText.Quote(name)}, which is not a layer of this service. "
                        + "Use the names listed by GetCapabilities; upper and lower case matter."
                );
            }
        }
        return layers.DrainToImmutable();
    }

    // A method of its own: a lambda here would cost an object for each layer of every map.
    private static UnavailableLayer? FindUnavailable(Snapshot snapshot, string name)
    {
        foreach (var layer in snapshot.Unavailable)
        {
            if (layer.Definition.Name == name)
            {
                return layer;
            }
        }
        return null;
    }

    /// <summary>
    /// One entry per layer, or null for the default style of every layer. OGC 06-042, 7.3.3.4 allows
    /// "STYLES=" and "STYLES=,,," for that, and empty entries between named ones.
    /// </summary>
    private static string[]? ReadStyles(WmsParameters parameters, int layers)
    {
        if (parameters.Optional(WmsParameter.Styles) is not { } text || !text.AsSpan().ContainsAnyExcept(','))
        {
            return null;
        }
        var count = text.AsSpan().Count(',') + 1;
        return count == layers
            ? text.Split(',')
            : throw Invalid(
                $"STYLES has {count} {(count == 1 ? "entry" : "entries")}, but LAYERS has {layers}. "
                    + "Send one style per layer, empty for the default, or STYLES= for all defaults."
            );
    }

    private static CompiledStyle FindStyle(LayerDefinition layer, ImmutableArray<CompiledStyle> styles, string name)
    {
        if (name.Length == 0)
        {
            return styles.FirstOrDefault(style => style.Name == "default") ?? styles[0];
        }
        foreach (var style in styles)
        {
            if (style.Name == name)
            {
                return style;
            }
        }
        throw new MapvoltException(
            ErrorKind.UnknownStyle,
            $"STYLES contains {RequestText.Quote(name)}, but layer {layer.Name} has no such style. "
                + "Use a style listed for this layer by GetCapabilities, or an empty entry for the default."
        );
    }

    private static Crs ReadCrs(WmsParameters parameters, WmsVersion version, ImmutableArray<Crs> offered)
    {
        var (expected, other) =
            version == WmsVersion.V130 ? (WmsParameter.Crs, WmsParameter.Srs) : (WmsParameter.Srs, WmsParameter.Crs);
        var name = WmsParameters.NameOf(expected);
        var id = parameters.Optional(expected);
        if (id is null)
        {
            var found = parameters.Optional(other) is null
                ? ""
                : $" {WmsParameters.NameOf(other)} belongs to the other version.";
            throw new MapvoltException(
                ErrorKind.MissingParameter,
                $"{name} is missing or empty. WMS {(version == WmsVersion.V130 ? "1.3.0" : "1.1.1")} expects it."
                    + $"{found} Add {name}={offered[0].Id}."
            );
        }
        // Only what the Capabilities of this version show; the first entry is the default.
        foreach (var crs in offered)
        {
            if (crs.Id == id)
            {
                return crs;
            }
        }

        throw new MapvoltException(
            ErrorKind.UnknownCrs,
            $"{name} {RequestText.Quote(id)} is not offered. Use one of: {string.Join(", ", offered.Select(crs => crs.Id))}."
        );
    }

    /// <summary>OGC 06-042, 7.3.3.6: a box whose minimum is not below its maximum is an error.</summary>
    private static Box ReadBox(WmsParameters parameters, Crs crs, WmsVersion version, PixelSize size)
    {
        const string Example = "BBOX=<four numbers: minimum of both axes, maximum of both axes>";
        var text = parameters.Required(WmsParameter.Bbox, Example);
        if (text.Length > LongestBbox)
        {
            throw Invalid(
                $"BBOX has {text.Length} characters. The limit is {LongestBbox}. Send four numbers with fewer digits."
            );
        }

        Span<double> numbers = stackalloc double[4];
        var count = 0;
        foreach (var part in text.AsSpan().Split(','))
        {
            // Decimal and exponential notation as in OGC 06-042, 6.5. No spaces (6.8.2), no NaN, no infinity.
            const NumberStyles Style =
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
            if (
                count == 4
                || !double.TryParse(text.AsSpan(part), Style, CultureInfo.InvariantCulture, out numbers[count])
                || !double.IsFinite(numbers[count])
            )
            {
                count = -1;
                break;
            }
            count++;
        }
        if (count != 4)
        {
            throw Invalid(
                $"BBOX {RequestText.Quote(text)} is not a list of four numbers. "
                    + "Write them with a decimal point and commas between them, for example BBOX=0,0,1000.5,1000.5."
            );
        }

        var box = AxisOrder.Read(new AxisBox(numbers[0], numbers[1], numbers[2], numbers[3]), crs, version);
        if (!(box.MaxX > box.MinX && box.MaxY > box.MinY))
        {
            throw Invalid(
                $"BBOX {RequestText.Quote(text)} has no area. The order is {OrderText(crs, version)}, "
                    + "and each minimum must be smaller than its maximum."
            );
        }
        var metres = MapScale.MetresPerUnit(crs);
        var (east, north) = (box.MaxX - box.MinX, box.MaxY - box.MinY);
        if (IsTooLarge(east * metres) || IsTooLarge(north * metres))
        {
            throw Invalid($"BBOX {RequestText.Quote(text)} is too large to draw. Send a box on the map.");
        }
        if (IsTooSmall(east * metres, size.Width) || IsTooSmall(north * metres, size.Height))
        {
            throw Invalid(
                $"BBOX {RequestText.Quote(text)} is too small for {size.Width} x {size.Height} pixels. A pixel stands "
                    + $"for at least 0.01 mm, so send a box of at least {SmallestSide(size.Width, metres)} to the east "
                    + $"and {SmallestSide(size.Height, metres)} to the north in units of {crs.Id}, or ask for fewer pixels."
            );
        }
        return box;
    }

    // The scale and the pixels per unit must be ordinary numbers, or the drawing code gets infinities and zeros.
    // The largest number made from a side is the scale of one pixel, metres / 0.00028. This asks for a little more
    // and so ends at 1e303 m, where the pixels per unit are still far above the smallest double.
    private static bool IsTooLarge(double metres) => !double.IsFinite(metres / SmallestPixel);

    private static bool IsTooSmall(double metres, int pixels) => metres / pixels < SmallestPixel * (1 - Rounding);

    /// <summary>
    /// A side that will be accepted: 0.1% more than the limit and rounded up to three digits, because a corner far
    /// from the origin cannot hold the exact length.
    /// </summary>
    private static string SmallestSide(int pixels, double metresPerUnit)
    {
        var side = pixels * SmallestPixel / metresPerUnit * 1.001;
        var step = Math.Pow(10, Math.Floor(Math.Log10(side)) - 2);
        return ((decimal)(Math.Ceiling(side / step) * step)).ToString(
            "0.####################",
            CultureInfo.InvariantCulture
        );
    }

    private static string OrderText(Crs crs, WmsVersion version) =>
        AxisOrder.IsNorthFirst(crs, version)
            ? $"minimum north, minimum east, maximum north, maximum east for {crs.Id} in WMS 1.3.0"
            : "minimum east, minimum north, maximum east, maximum north";

    private static int ReadSide(WmsParameters parameters, WmsParameter side, int limit)
    {
        var name = WmsParameters.NameOf(side);
        var text = parameters.Required(side, $"{name}=<whole number from 1 to {limit}>");
        return
            int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pixels)
            && pixels >= 1
            && pixels <= limit
            ? pixels
            : throw Invalid(
                $"{name} {RequestText.Quote(text)} is not a whole number from 1 to {limit}. "
                    + "Ask for a smaller picture, or for several pictures side by side."
            );
    }

    private static void CheckFormat(WmsParameters parameters)
    {
        var format = parameters.Required(WmsParameter.Format, $"FORMAT={Png}");
        if (!format.Equals(Png, StringComparison.OrdinalIgnoreCase))
        {
            throw new MapvoltException(
                ErrorKind.UnknownFormat,
                $"FORMAT {RequestText.Quote(format)} is not offered. Use FORMAT={Png}."
            );
        }
    }

    /// <summary>OGC 06-042, 7.3.3.9 names TRUE and FALSE, 6.5 adds 1 and 0. Leaflet and OpenLayers write lower case.</summary>
    private static bool ReadTransparent(WmsParameters parameters)
    {
        var text = parameters.Optional(WmsParameter.Transparent);
        if (text is null or "0" || text.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return text is "1" || text.Equals("TRUE", StringComparison.OrdinalIgnoreCase)
            ? true
            : throw Invalid($"TRANSPARENT {RequestText.Quote(text)} cannot be read. Use TRUE or FALSE.");
    }

    /// <summary>OGC 06-042, 7.3.3.10: 0xRRGGBB with a lower case x. White if it is missing.</summary>
    private static Rgba ReadBackground(WmsParameters parameters)
    {
        var text = parameters.Optional(WmsParameter.BgColor);
        if (text is null)
        {
            return new Rgba(255, 255, 255, 255);
        }
        return
            text.Length == 8
            && text.StartsWith("0x", StringComparison.Ordinal)
            && int.TryParse(
                text.AsSpan(2),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var colour
            )
            ? new Rgba((byte)(colour >> 16), (byte)(colour >> 8), (byte)colour, 255)
            : throw Invalid(
                $"BGCOLOR {RequestText.Quote(text)} cannot be read. Use 0xRRGGBB, for example 0xFFFFFF for white."
            );
    }

    private static MapvoltException Invalid(string message) => new(ErrorKind.InvalidParameter, message);
}
