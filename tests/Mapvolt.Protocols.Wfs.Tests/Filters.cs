using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>The layers of the recorded filters, the fixed texts, and a tree as one line of text.</summary>
internal static class Filters
{
    public const string Fes = "http://www.opengis.net/fes/2.0";
    public const string Gml = "http://www.opengis.net/gml/3.2";
    public const string Parsing = "OperationParsingFailed";
    public const string Invalid = WfsException.InvalidParameterValue;
    public const string NotSupported = WfsException.OptionNotSupported;

    public const string NotVersion2 =
        "FILTER must be a Filter of version 2.0. Begin it with <Filter xmlns=\"http://www.opengis.net/fes/2.0\">. In OpenLayers give writeFilter the version '2.0.0'.";
    public const string OldPropertyName =
        "FILTER uses PropertyName, which belongs to an older version. Use ValueReference.";
    public const string Gml31 = "FILTER has an Envelope of GML 3.1. Use xmlns:gml=\"http://www.opengis.net/gml/3.2\".";
    public const string NotWellFormed = "FILTER is not well-formed XML, or has a DOCTYPE";

    public static readonly AnswerCrs Urn4326 = new(Wgs84, "urn:ogc:def:crs:EPSG::4326", true);
    public static readonly AnswerCrs Urn3857 = new(Mercator, "urn:ogc:def:crs:EPSG::3857", false);

    /// <summary>The layers of the recordings with the types of their schema, and one column of each type.</summary>
    public static readonly Snapshot Document = Snapshot(
        null,
        Layer("parcels", Mercator)
            .Table([
                new("id", AttributeType.Int32),
                new("ad", AttributeType.Text),
                new("kind", AttributeType.Text),
                new("floors", AttributeType.Int32),
                new("area", AttributeType.Double),
                new("price", AttributeType.Decimal),
                new("code", AttributeType.Text),
                new("built", AttributeType.Date),
                new("updated", AttributeType.Instant),
                new("İlçe Sınırı", AttributeType.Text),
            ]),
        Layer("places", Wgs84)
            .Table(
                [new("id", AttributeType.Int32), new("name", AttributeType.Text), new("pop", AttributeType.Int32)],
                GeometryKind.Point
            ),
        Layer("samples").Table(ValuePages.Types, GeometryKind.Point)
    );

    public static string Unsupported(string element) =>
        $"FILTER uses '{element}', which is not supported. Use comparisons, PropertyIsLike, PropertyIsBetween, PropertyIsNull, And, Or, Not and BBOX.";

    public static string Undeclared(string prefix) =>
        $"FILTER uses the prefix '{prefix}' without declaring it. Add xmlns:fes=\"{Fes}\" for the filter and xmlns:gml=\"{Gml}\" for an Envelope.";

    public static string TwoLiterals(string element) =>
        $"FILTER compares two literals in {element}. Compare a property with a literal.";

    public static string NoProperty(string layer, string name) => $"Layer {layer} has no property '{name}'.";

    public static string NotComparable(string name) => $"Property '{name}' cannot be compared.";

    public static string OnlyGeometry(string layer) =>
        $"BBOX in FILTER can only test the geometry of layer {layer}: name 'geom' or no property.";

    /// <summary>WFS 2.0 (09-025r2, 7.9.2.5.3.4) reads a geometry without a CRS in the default CRS of the type.</summary>
    /// <param name="srsName">As the client sent SRSNAME.</param>
    public static string NoSrsName(string layer, string srsName) =>
        $"The Envelope in FILTER has no srsName. WFS 2.0 reads it in the CRS of layer {layer}, {DefaultCrs(layer)}, but SRSNAME names '{srsName}', so it is not clear which CRS the numbers are in. Write srsName in the Envelope. For ogr2ogr with -spat and -t_srs, put SRSNAME with the same CRS as -t_srs into the WFS: address, or reproject in a second step.";

    /// <summary>As DefaultCRS in the Capabilities: parcels is stored in EPSG:3857, places in EPSG:4326.</summary>
    private static string DefaultCrs(string layer) =>
        layer switch
        {
            "parcels" => "urn:ogc:def:crs:EPSG::3857",
            "places" => "urn:ogc:def:crs:EPSG::4326",
            _ => throw new ArgumentException($"No CRS known for layer {layer}.", nameof(layer)),
        };

    public static RowFilter Read(string xml, string layer = "parcels", AnswerCrs? requested = null) =>
        FilterReader.Read(
            xml,
            FeatureTypes.Find(Document, layer)!,
            requested,
            new Projection(),
            FeatureTypes.DefaultNamespace
        );

    /// <summary>The tree of a whole filter as text.</summary>
    public static string Tree(string xml, string layer = "parcels", AnswerCrs? requested = null) =>
        Text(Read(xml, layer, requested));

    /// <summary>The tree of one test inside a Filter with the prefix fes.</summary>
    public static string Of(string predicate, string layer = "parcels", AnswerCrs? requested = null) =>
        Tree(Wrap(predicate), layer, requested);

    public static string Wrap(string predicate) =>
        $"<fes:Filter xmlns:fes=\"{Fes}\" xmlns:gml=\"{Gml}\" xmlns:mapvolt=\"urn:mapvolt:features\">{predicate}</fes:Filter>";

    public static string Compare(
        string element,
        string property,
        string literal,
        bool literalFirst = false,
        string attributes = ""
    )
    {
        var (name, value) = (
            $"<fes:ValueReference>{property}</fes:ValueReference>",
            $"<fes:Literal>{literal}</fes:Literal>"
        );
        return $"<fes:{element}{attributes}>{(literalFirst ? value + name : name + value)}</fes:{element}>";
    }

    /// <summary>The error of a filter, after the checks that hold for every one.</summary>
    public static WfsException Refused(string xml, string layer = "parcels", AnswerCrs? requested = null)
    {
        var error = Assert.Throws<WfsException>(() => Read(xml, layer, requested));
        Assert.Equal(("filter", 400), (error.Locator, error.Status));
        return error;
    }

    public static WfsException RefusedOf(string predicate, string layer = "parcels", AnswerCrs? requested = null) =>
        Refused(Wrap(predicate), layer, requested);

    public static void AssertIs(string code, string text, WfsException error) =>
        Assert.Equal((code, text), (error.Code, error.Message));

    /// <summary>
    /// Forms that mean the same are written the same: AnyOf with one value is Equal, AllOf and Or with one item are
    /// the item. Text is in quotes, an integer bare, a double with d. A box is east first.
    /// </summary>
    public static string Text(RowFilter filter) =>
        filter switch
        {
            AllOf { Items.Length: 1 } one => Text(one.Items[0]),
            Or { Items.Length: 1 } one => Text(one.Items[0]),
            AnyOf { Values.Length: 1 } one => Text(new Compare(one.Column, CompareOperator.Equal, one.Values[0])),
            AllOf all => $"AllOf({string.Join(", ", all.Items.Select(Text))})",
            Or or => $"Or({string.Join(", ", or.Items.Select(Text))})",
            Not not => $"Not({Text(not.Item)})",
            Compare compare => $"{compare.Operator}({compare.Column}, {Value(compare.Value)})",
            AnyOf any => $"AnyOf({any.Column}, [{string.Join(", ", any.Values.Select(Value))}])",
            IsNull isNull => $"IsNull({isNull.Column})",
            Like like => $"Like({like.Column}, '{like.Pattern}', {(like.MatchCase ? "true" : "false")})",
            PlacedBox placed => $"PlacedBox({placed.Crs.Id}, {Numbers(placed.Box)})",
            InBox inBox => $"InBox({Numbers(inBox.Box)})",
            _ => throw new InvalidOperationException($"A tree has no {filter.GetType().Name}."),
        };

    private static string Value(object value) =>
        value switch
        {
            string text => $"'{text}'",
            long number => number.ToString(CultureInfo.InvariantCulture),
            double number => $"{number.ToString("R", CultureInfo.InvariantCulture)}d",
            bool flag => flag ? "true" : "false",
            _ => throw new InvalidOperationException($"A tree has no value of type {value.GetType().Name}."),
        };

    private static string Numbers(Box box) =>
        string.Join(
            ' ',
            new[] { box.MinX, box.MinY, box.MaxX, box.MaxY }.Select(n => n.ToString("R", CultureInfo.InvariantCulture))
        );

    /// <summary>The systems of the sample. It throws for any other, so the reader may only ask for offered ones.</summary>
    public sealed class Projection : IProjection
    {
        public Crs Resolve(string id) =>
            id switch
            {
                "EPSG:4326" => Wgs84,
                "EPSG:3857" => Mercator,
                "CRS:84" => GeometryPages.Crs84,
                _ => throw new InvalidOperationException($"Asked for {id}."),
            };

        public Crs Connect(Crs table, Box? extent, ImmutableArray<Crs> others) => throw new NotSupportedException();

        public PixelBatch ToPixels(ICpuSlot s, GeometryBatch b, Crs f, MapView v, float t, IMemoryLease m) =>
            throw new NotSupportedException();

        public int Transform(ICpuSlot slot, Crs from, Crs to, Span<double> xy) => throw new NotSupportedException();

        public Box? TransformBounds(ICpuSlot slot, Crs from, Crs to, Box box) => throw new NotSupportedException();
    }
}
