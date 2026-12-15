using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs;

/// <summary>
/// The answers of DescribeFeatureType for one snapshot: one piece of bytes for each available type, plus head and end.
/// They are made once and never copied. They hold no address and no rights, so all clients share them; each request
/// takes the pieces of the types that its client may take.
/// </summary>
internal sealed class Schemas
{
    private readonly ReadOnlyMemory<byte> _head;
    private readonly ReadOnlyMemory<byte> _end = Encoding.UTF8.GetBytes("</xsd:schema>\n");
    private readonly FrozenDictionary<string, ReadOnlyMemory<byte>> _pieces; // by the name of the layer
    private readonly FrozenDictionary<string, FeatureType> _types;

    /// <summary>All types of the snapshot, also those that are away, whoever may take them.</summary>
    public ImmutableArray<FeatureType> Types { get; }

    public Schemas(Snapshot snapshot)
    {
        Types = FeatureTypes.Offered(snapshot);
        _head = Head(FeatureTypes.NamespaceOf(snapshot.Server));
        _types = Types.ToFrozenDictionary(type => type.Definition.Name, StringComparer.Ordinal);
        _pieces = Types
            .Where(type => type.IsAvailable)
            .ToFrozenDictionary(type => type.Definition.Name, Piece, StringComparer.Ordinal);
    }

    /// <summary>As <see cref="FeatureTypes.Find"/>, without making the type again.</summary>
    /// <param name="client">Null: nobody, who gets only what is public.</param>
    public FeatureType? Find(string name, string? client = null) =>
        _types.GetValueOrDefault(FeatureTypes.WithoutPrefix(name)) is { } type
        && FeatureTypes.IsSeenBy(type.Definition, client)
            ? type
            : null;

    /// <summary>The types that the client may take, in the order of the document.</summary>
    public ImmutableArray<FeatureType> TypesFor(string? client) =>
        [.. Types.Where(type => FeatureTypes.IsSeenBy(type.Definition, client))];

    /// <summary>The pieces of one schema with these types, in this order. All of them are available.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Of(ImmutableArray<FeatureType> types) =>
        [_head, .. types.Select(type => _pieces[type.Definition.Name]), _end];

    private static ReadOnlyMemory<byte> Head(string ns)
    {
        var escaped = new ArrayBufferWriter<byte>();
        GmlWriter.WriteText(Encoding.UTF8.GetBytes(ns), isAttribute: true, escaped);
        ns = Encoding.UTF8.GetString(escaped.WrittenSpan);
        return Encoding.UTF8.GetBytes(
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:gml="http://www.opengis.net/gml/3.2" xmlns:{FeatureTypes.Prefix}="{ns}" targetNamespace="{ns}" elementFormDefault="qualified" version="1.0">
            <xsd:import namespace="http://www.opengis.net/gml/3.2" schemaLocation="http://schemas.opengis.net/gml/3.2.1/gml.xsd"/>

            """
        );
    }

    private static ReadOnlyMemory<byte> Piece(FeatureType type)
    {
        var name = type.Definition.Name; // the document allows only characters that need no escape
        var text = new StringBuilder();
        text.Append(
            $"<xsd:complexType name=\"{name}Type\"><xsd:complexContent><xsd:extension base=\"gml:AbstractFeatureType\"><xsd:sequence>\n"
        );
        foreach (var column in type.Columns)
        {
            AppendElement(text, column.Name, $"xsd:{TypeOf(column.Type)}");
        }
        if (type.Geometry is { } geometry)
        {
            var facts = type.Layer!.Facts;
            AppendElement(text, geometry, $"gml:{TypeOf(facts)}PropertyType");
            if (RestrictedTo(facts) is { } plain)
            {
                // Replaces the line end: the comment stands directly after the element, in the byte form of GDAL.
                text.Length--;
                text.Append($" <!-- restricted to {plain} -->\n");
            }
        }
        text.Append(
            $"</xsd:sequence></xsd:extension></xsd:complexContent></xsd:complexType>\n<xsd:element name=\"{name}\" type=\"{FeatureTypes.Prefix}:{name}Type\" substitutionGroup=\"gml:AbstractFeature\"/>\n"
        );
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static void AppendElement(StringBuilder text, string column, string type) =>
        text.Append($"<xsd:element name=\"{XmlNames.Escape(column)}\" type=\"{type}\" minOccurs=\"0\"/>\n");

    /// <summary>QGIS does not know duration and base64Binary, so ISO 8601 and Base64 are strings.</summary>
    private static string TypeOf(AttributeType type) =>
        type switch
        {
            AttributeType.Boolean => "boolean",
            AttributeType.Int32 => "int",
            AttributeType.Int64 => "long",
            AttributeType.Decimal => "decimal",
            AttributeType.Double => "double",
            AttributeType.Date => "date",
            AttributeType.Time => "time",
            AttributeType.LocalDateTime or AttributeType.Instant => "dateTime",
            _ => "string",
        };

    private static string TypeOf(LayerFacts facts)
    {
        var single = facts.OnlyKind switch
        {
            GeometryKind.Point => "Point",
            GeometryKind.Line => "Curve",
            GeometryKind.Polygon => "Surface",
            _ => null,
        };
        return single is null ? "Geometry"
            : facts.Multi ? $"Multi{single}"
            : single;
    }

    /// <summary>
    /// GML 3.2 has no property type for a LineString or a Polygon, and GDAL opens a Curve as a compound curve unless
    /// this comment narrows it. Curves of PostGIS are made straight before they are written, so a line or area column
    /// only ever sends LineStrings or Polygons. Points and geometries of no certain kind need none.
    /// </summary>
    private static string? RestrictedTo(LayerFacts facts)
    {
        var single = facts.OnlyKind switch
        {
            GeometryKind.Line => "LineString",
            GeometryKind.Polygon => "Polygon",
            _ => null,
        };
        return single is not null && facts.Multi ? $"Multi{single}" : single;
    }
}
