using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Whole schemas against the stored bytes. schemas/README.md says where those come from.</summary>
public sealed class SchemaTests
{
    private static readonly AttributeColumn _id = new("id", AttributeType.Int32);
    private static readonly AttributeColumn _name = new("name", AttributeType.Text);
    private static readonly AttributeColumn _owner = new("owner", AttributeType.Text);
    private static readonly AttributeColumn[] _columns = [_id, _name, new("area", AttributeType.Double)];

    private static readonly Dictionary<string, CompiledLayer[]> _documents = new()
    {
        ["parcels"] = [Layer("parcels").Table([_id, new("2nd", AttributeType.Text)])],
        ["values"] = [Layer("samples").Table(ValuePages.Types, GeometryKind.Point)],
        ["names"] =
        [
            Layer("visits")
                .Table(
                    [
                        .. ValuePages.All["names"].Layout.Columns,
                        new("İlçe Sınırı", AttributeType.Text),
                        new("a_x0020_b", AttributeType.Text), // not the name of the column "a b"
                        new("\"<&", AttributeType.Text),
                    ],
                    GeometryKind.Point,
                    geometry: "the geom"
                ),
        ],
        ["geometries"] =
        [
            Layer("places").Table([_name], GeometryKind.Point),
            Layer("tracks").Table([], GeometryKind.Line),
            Layer("areas").Table([], GeometryKind.Polygon),
            Layer("stops").Table([], GeometryKind.Point, multi: true),
            Layer("streams").Table([], GeometryKind.Line, multi: true),
            Layer("districts").Table([], GeometryKind.Polygon, multi: true),
            Layer("shapes").Table([new("kind", AttributeType.Text)], kind: null, multi: true),
            Layer("curiosities").Table([], kind: null, multi: false),
        ],
        ["properties"] =
        [
            Layer("everything").Table(_columns),
            Layer("without-key").Table(_columns, properties: ["area", "name"]),
            Layer("twice").Table(_columns, properties: ["name", "id", "name"]),
            Layer("geometry_named").Table(_columns, properties: ["id", "geom", "name", "geom"]),
            Layer("nothing").Table(_columns, properties: []),
        ],
        ["empty"] = [Layer("rivers", services: LayerServices.Wms), Layer("notes", key: [])],
    };

    public static TheoryData<string> Names => [.. _documents.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_schema_is_the_stored_file(string name)
    {
        await using var server = TestServer.Start();

        Assert.Equal(Stored(name), await server.GetSchemaAsync(snapshot: Snapshot(null, _documents[name])));
    }

    [Theory]
    [InlineData("https://maps.example.org/gis/features", "https://maps.example.org/gis/features")]
    [InlineData("https://maps.example.org/?a=1&b=2", "https://maps.example.org/?a=1&amp;b=2")]
    public async Task The_namespace_is_that_of_the_document(string configured, string written)
    {
        await using var server = TestServer.Start();
        var snapshot = Snapshot(Server(featureNamespace: configured), _documents["parcels"]);

        Assert.Equal(
            Stored("parcels").Replace("urn:mapvolt:features", written, StringComparison.Ordinal),
            await server.GetSchemaAsync(snapshot: snapshot)
        );
    }

    /// <summary>Nobody learns from a schema that the table has more columns than WFS publishes.</summary>
    [Fact]
    public async Task A_hidden_column_an_unreadable_one_and_a_missing_one_look_the_same()
    {
        await using var server = TestServer.Start();
        var hidden = Layer("parcels").Table([_id, _owner, _name], properties: ["id", "name"]);
        var unreadable = Layer("parcels").Table([_id, _name], properties: ["id", "owner", "name"]);
        var missing = Layer("parcels").Table([_id, _name]);

        var expected = await server.GetSchemaAsync(snapshot: Snapshot(null, missing));

        Assert.DoesNotContain("owner", expected, StringComparison.Ordinal);
        Assert.Equal(expected, await server.GetSchemaAsync(snapshot: Snapshot(null, hidden)));
        Assert.Equal(expected, await server.GetSchemaAsync(snapshot: Snapshot(null, unreadable)));
        foreach (var layer in new[] { hidden, unreadable, missing })
        {
            Assert.Null(FeatureTypes.Find(Snapshot(null, layer), "parcels")!.Find("owner"));
        }
    }

    private static string Stored(string name) => Page.Stored($"{name}.xsd", "schemas");
}
