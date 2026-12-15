using System.Collections.Frozen;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// From a document with <c>clients</c> and <c>access</c> to the rights in the snapshot. A client has what the public has,
/// plus its own entry: without a key only roads, surveyors also see parcels on a map, planning has everything.
/// </summary>
[Trait("Package", "Access")]
public sealed class AccessDocumentTests
{
    private const string Top = "version: 1\nsources:\n  city: { type: postgis, connection: env:CITY_DB }\n";

    /// <summary>A city with one public layer, one for both clients and one for planning alone.</summary>
    public const string CityMaps =
        "version: 1\n"
        + "server:\n  title: City maps\n  public_url: https://maps.example.org/gis\n"
        + "sources:\n  city: { type: postgis, connection: \"env:CITY_DB\" }\n"
        + "clients:\n  planning: {}\n  surveyors: {}\n"
        + "layers:\n"
        + "  roads:\n    source: city\n    table: osm.roads\n    access: { public: all }\n"
        + "  parcels:\n    source: city\n    table: cadastre.parcels\n    access: { surveyors: map, planning: all }\n"
        + "  permits:\n    source: city\n    table: planning.building_permits\n    access: { planning: all }\n";

    private static FrozenDictionary<string, LayerRights> Rights(params (string Who, LayerRights What)[] entries) =>
        entries.ToFrozenDictionary(e => e.Who, e => e.What, StringComparer.Ordinal);

    private static async Task<Snapshot> SnapshotOf(string text)
    {
        var result = await new SilentSourceWorld().Compile(text, null);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return result.Snapshot;
    }

    private static void SameRights(FrozenDictionary<string, LayerRights> expected, LayerDefinition layer) =>
        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), layer.Access.OrderBy(e => e.Key));

    // ---- the rights ----

    [Theory]
    [InlineData(null, "roads", LayerRights.All)]
    [InlineData(null, "parcels", LayerRights.None)]
    [InlineData(null, "permits", LayerRights.None)]
    [InlineData("surveyors", "roads", LayerRights.All)]
    [InlineData("surveyors", "parcels", LayerRights.Map)]
    [InlineData("surveyors", "permits", LayerRights.None)]
    [InlineData("planning", "roads", LayerRights.All)]
    [InlineData("planning", "parcels", LayerRights.All)]
    [InlineData("planning", "permits", LayerRights.All)]
    public async Task Each_client_has_what_the_public_has_plus_its_own_entry(
        string? client,
        string layer,
        LayerRights expected
    )
    {
        var snapshot = await SnapshotOf(CityMaps);

        Assert.Equal(expected, snapshot.Layers[layer].Definition.RightsOf(client));
    }

    [Fact]
    public async Task The_snapshot_names_the_clients_and_holds_the_access_as_written()
    {
        var snapshot = await SnapshotOf(CityMaps);

        Assert.Equal(["planning", "surveyors"], snapshot.Clients.Order(StringComparer.Ordinal));
        SameRights(Rights(("public", LayerRights.All)), snapshot.Layers["roads"].Definition);
        SameRights(
            Rights(("surveyors", LayerRights.Map), ("planning", LayerRights.All)),
            snapshot.Layers["parcels"].Definition
        );
        SameRights(Rights(("planning", LayerRights.All)), snapshot.Layers["permits"].Definition);
        SameRights(
            Rights(("public", LayerRights.Features)),
            (await SnapshotOf(CityMaps.Replace("public: all", "public: features"))).Layers["roads"].Definition
        );
    }

    [Fact]
    public void Block_and_flow_form_are_the_same_document()
    {
        var block = CityMaps
            .Replace("clients:\n  planning: {}\n  surveyors: {}\n", "clients:\n  surveyors: {}\n  planning: {}\n")
            .Replace(
                "    access: { surveyors: map, planning: all }\n",
                "    access:\n      planning: all\n      surveyors: map\n"
            );

        Assert.Equal(Parse(CityMaps).Digest, Parse(block).Digest);
        Assert.NotEqual(Parse(CityMaps).Digest, Parse(CityMaps.Replace("surveyors: map", "surveyors: all")).Digest);
        Assert.NotEqual(
            Parse(CityMaps).Digest,
            Parse(CityMaps.Replace("  surveyors: {}\n", "  surveyors: {}\n  imar: {}\n")).Digest
        );
    }

    /// <summary>The map is ordinal, and nothing else in the server makes the two names one.</summary>
    [Fact]
    public async Task Planning_and_Planning_are_two_clients_and_neither_gets_the_rights_of_the_other()
    {
        var text =
            Top
            + "clients:\n  planning: {}\n  Planning: {}\n"
            + "layers:\n"
            + "  lakes:\n    source: city\n    table: t.lakes\n    access: { planning: all }\n"
            + "  rivers:\n    source: city\n    table: t.rivers\n    access: { Planning: map }\n";

        var snapshot = await SnapshotOf(text);
        LayerDefinition lakes = snapshot.Layers["lakes"].Definition,
            rivers = snapshot.Layers["rivers"].Definition;

        Assert.Equal(["Planning", "planning"], snapshot.Clients.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("PLANNING", (IReadOnlySet<string>)snapshot.Clients);
        Assert.Equal(LayerRights.All, lakes.RightsOf("planning"));
        Assert.Equal(LayerRights.None, lakes.RightsOf("Planning"));
        Assert.Equal(LayerRights.Map, rivers.RightsOf("Planning"));
        Assert.Equal(LayerRights.None, rivers.RightsOf("planning"));
        Assert.False(lakes.Access.ContainsKey("Planning"));
        Assert.False(rivers.Access.ContainsKey("planning"));
    }

    // ---- public by default only without clients ----

    /// <summary>
    /// The digests that the code of commit ec5173f gave for these documents, before the reader knew clients. The same
    /// document must give the same snapshot, digest included.
    /// </summary>
    public static TheoryData<string, string> Today =>
        new()
        {
            { Example.Text, "0569194276c12a378b1f686f88966916d085326d99989fd55f8bbb7a933d1449" },
            {
                Head + Layer("lakes") + Layer("rivers", "land", "    services: [wms]\n"),
                "ad0884a7c42d617b6a253ef525790b4e6b16cafc918f50c66d5b37c741e13fcd"
            },
            {
                "version: 1\nserver: { title: \"Göller İzmir\" }\nsources: {}\nlayers: {}\n",
                "d479d95190741e7194c8fd15ebba99e5033e14068a0d1b0959808770c72239f8"
            },
        };

    [Theory]
    [MemberData(nameof(Today))]
    public void A_document_without_clients_keeps_its_digest(string text, string digest) =>
        Assert.Equal(digest, Parse(text).Digest);

    [Fact]
    public async Task A_document_without_clients_gives_the_warnings_of_today_and_no_other()
    {
        var result = await SnapshotCompiler.CompileAsync(
            Parse(Example.Text),
            1,
            new FakeSources(FakeSource.ForExample()),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            [
                "line 7, column 9: server.crs: EPSG:5254 is not offered. This version draws maps in EPSG:3857 only.",
                "line 7, column 22: server.crs: EPSG:2320 is not offered. This version draws maps in EPSG:3857 only.",
            ],
            result.Warnings.Select(w => w.ToString())
        );
    }

    /// <summary>
    /// With clients, nothing is public that the document does not call public: a layer whose access is gone or broken
    /// stops the whole document, and no snapshot comes out of it.
    /// </summary>
    [Theory]
    [InlineData("    access: { public: all }\n", "")]
    [InlineData("    access: { surveyors: map, planning: all }\n", "")]
    [InlineData("    access: { planning: all }\n", "")]
    [InlineData("    access: { planning: all }\n", "    access: { planning: al }\n")]
    [InlineData("    access: { planning: all }\n", "    access: { Planning: all }\n")]
    [InlineData("    access: { planning: all }\n", "    access: {}\n")]
    [InlineData("    access: { planning: all }\n", "    access:\n")]
    public void A_missing_or_broken_access_never_falls_back_to_public(string line, string instead)
    {
        var text = CityMaps.Replace(line, instead, StringComparison.Ordinal);
        Assert.NotEqual(CityMaps, text);
        Assert.True(ConfigurationDocument.Parse(CityMaps).IsValid, "the document of the city is refused");

        var parsed = ConfigurationDocument.Parse(text);

        Assert.False(parsed.IsValid, $"accepted:\n{text}");
        Assert.Contains(parsed.Errors, e =>
            e.Path.StartsWith("layers.", StringComparison.Ordinal)
            && e.Path.Contains(".access", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task With_clients_every_layer_may_be_public_when_the_document_says_so()
    {
        var text = CityMaps
            .Replace("{ surveyors: map, planning: all }", "{ public: all }")
            .Replace("{ planning: all }", "{ public: map }");

        var snapshot = await SnapshotOf(text);

        Assert.Equal(2, snapshot.Clients.Count);
        Assert.Equal(LayerRights.All, snapshot.Layers["parcels"].Definition.RightsOf(null));
        Assert.Equal(LayerRights.Map, snapshot.Layers["permits"].Definition.RightsOf(null));
        Assert.Equal(LayerRights.Map, snapshot.Layers["permits"].Definition.RightsOf("planning"));
    }

    // ---- every way to a snapshot ----

    [Fact]
    public async Task A_start_with_known_facts_and_a_layer_that_is_off_keeps_clients_and_access()
    {
        var text = CityMaps.Replace("table: cadastre.parcels", "table: t.lakes").Replace("  parcels:", "  lakes:");

        var active = await RunningUnavailable.World(("lakes", "busy")).CompileActive(text, known: null);

        Assert.Equal(["planning", "surveyors"], active.Snapshot.Clients.Order(StringComparer.Ordinal));
        var lakes = Assert.Single(active.Snapshot.Unavailable).Definition;
        SameRights(Rights(("surveyors", LayerRights.Map), ("planning", LayerRights.All)), lakes);
    }

    /// <summary>A right is removed while the database is down: the new clients and access are in the snapshot.</summary>
    [Fact]
    public async Task Another_client_and_access_alone_are_accepted_while_the_source_is_silent()
    {
        var running = await Running(CityMaps);
        var next = CityMaps
            .Replace("  surveyors: {}\n", "  surveyors: {}\n  imar: {}\n")
            .Replace("{ surveyors: map, planning: all }", "{ imar: features }");

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(next, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(["imar", "planning", "surveyors"], result.Snapshot.Clients.Order(StringComparer.Ordinal));
        SameRights(Rights(("imar", LayerRights.Features)), result.Snapshot.Layers["parcels"].Definition);
        Assert.Equal(RowsBefore, result.Snapshot.Layers["parcels"].Facts.EstimatedRows);
    }

    [Fact]
    public async Task Clients_that_are_gone_leave_the_snapshot()
    {
        var running = await Running(CityMaps);
        var next = CityMaps
            .Replace("  surveyors: {}\n", "")
            .Replace("{ surveyors: map, planning: all }", "{ planning: all }");

        var result = await new SilentSourceWorld().Compile(next, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(["planning"], result.Snapshot.Clients);
    }

    /// <summary>A client's value is a map kept for later settings; empty in every spelling, it is one client.</summary>
    [Theory]
    [InlineData("  surveyors:\n")]
    [InlineData("  surveyors: ~\n")]
    [InlineData("  surveyors: null\n")]
    [InlineData("  surveyors: { }\n")]
    public async Task A_client_without_settings_may_be_written_empty_in_every_form(string line)
    {
        var text = CityMaps.Replace("  surveyors: {}\n", line, StringComparison.Ordinal);
        Assert.NotEqual(CityMaps, text);

        var snapshot = await SnapshotOf(text);

        Assert.Equal(Parse(CityMaps).Digest, Parse(text).Digest);
        Assert.Equal(["planning", "surveyors"], snapshot.Clients.Order(StringComparer.Ordinal));
        Assert.Empty(DocumentComparison.Compare(Parse(CityMaps), Parse(text)));
    }

    // ---- the comparison of two documents ----

    [Fact]
    public void A_new_or_removed_client_is_a_change_with_its_name()
    {
        var before = Parse(CityMaps);
        var after = Parse(CityMaps.Replace("  surveyors: {}\n", "  surveyors: {}\n  imar: {}\n"));

        var added = DocumentComparison.Compare(before, after);
        var removed = DocumentComparison.Compare(after, before);

        var one = Assert.Single(added);
        var other = Assert.Single(removed);
        Assert.Equal((ChangeKind.Added, "clients.imar"), (one.Kind, one.Path));
        Assert.Equal((ChangeKind.Removed, "clients.imar"), (other.Kind, other.Path));
        var text = DocumentComparison.Describe(added, DocumentComparison.UnchangedLayers(before, after));
        Assert.Contains("imar", text, StringComparison.Ordinal);
        Assert.DoesNotContain("cannot say how", text, StringComparison.Ordinal);
        // A plain line: who may read more, and keys of a new client, are said by other checks, not here.
        foreach (
            var words in new[]
            {
                text,
                DocumentComparison.Describe(removed, 3),
                $"{one.Before} {one.After} {other.Before} {other.After}",
            }
        )
        {
            Assert.DoesNotContain("WIDER", words, StringComparison.Ordinal);
            Assert.DoesNotContain("audience", words, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("key", words, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(3, DocumentComparison.UnchangedLayers(before, after));
    }

    [Theory]
    [InlineData("{ surveyors: map, planning: all }", "{ surveyors: all, planning: all }")]
    [InlineData("{ surveyors: map, planning: all }", "{ planning: all }")]
    [InlineData("{ surveyors: map, planning: all }", "{ public: map, planning: all }")]
    public void Another_access_written_in_the_text_is_a_change_of_that_layer(string one, string other)
    {
        foreach (var (before, after) in new[] { (one, other), (other, one) })
        {
            var (a, b) = (Parse(CityMaps.Replace(one, before)), Parse(CityMaps.Replace(one, after)));

            var changes = DocumentComparison.Compare(a, b);

            Assert.NotEmpty(changes);
            Assert.All(changes, c => Assert.StartsWith("layers.parcels.access", c.Path, StringComparison.Ordinal));
            Assert.Equal(2, DocumentComparison.UnchangedLayers(a, b));
        }
    }

    /// <summary>The first client: layers that say <c>public: all</c> are the same as before, a restricted one is not.</summary>
    [Fact]
    public void Adding_the_first_client_changes_only_the_clients_and_the_layers_that_are_restricted()
    {
        var before = Parse(
            Top + "layers:\n  roads: { source: city, table: osm.roads }\n  permits: { source: city, table: t.p }\n"
        );
        var after = Parse(
            Top
                + "clients: { planning: {} }\nlayers:\n"
                + "  roads: { source: city, table: osm.roads, access: { public: all } }\n"
                + "  permits: { source: city, table: t.p, access: { planning: all } }\n"
        );

        var changes = DocumentComparison.Compare(before, after);

        Assert.Contains(changes, c => (c.Kind, c.Path) == (ChangeKind.Added, "clients.planning"));
        Assert.Contains(changes, c => c.Path.StartsWith("layers.permits.access", StringComparison.Ordinal));
        Assert.DoesNotContain(changes, c => c.Subject == "roads");
        Assert.Equal(1, DocumentComparison.UnchangedLayers(before, after));
    }

    // ---- warnings ----

    public static string Unused(string client) =>
        $"clients.{client}: no layer names this client in access, so its keys see only the public layers. "
        + "Give it a right in the access of a layer, or remove it.";

    public static string NoService(string layer, string who, string right, string service, string other) =>
        $"layers.{layer}.access.{who}: {right} gives nothing here, because the layer is not offered by "
        + $"{service.ToUpperInvariant()} (services). Write {other}, or add {service} to services.";

    [Fact]
    public async Task A_client_that_no_layer_names_is_a_warning_at_its_name()
    {
        var text = CityMaps.Replace("  surveyors: {}\n", "  surveyors: {}\n  imar: {}\n");

        var result = await new SilentSourceWorld().Compile(text, null);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(Unused("imar"), warning.Message);
        Assert.Equal("clients.imar", warning.Path);
        Assert.Equal(AccessErrorTests.Where(text, "imar"), (warning.Line, warning.Column));
        Assert.Empty((await new SilentSourceWorld().Compile(CityMaps, null)).Warnings);
    }

    [Theory]
    [InlineData("[wms]", "planning", "features", "wfs", "map")]
    [InlineData("[wfs]", "planning", "map", "wms", "features")]
    [InlineData("[wms]", "public", "features", "wfs", "map")]
    public async Task A_right_to_a_service_that_the_layer_does_not_offer_is_a_warning(
        string services,
        string who,
        string right,
        string service,
        string other
    )
    {
        var text = CityMaps.Replace(
            "    access: { planning: all }\n",
            $"    services: {services}\n    access: {{ {who}: {right}, surveyors: all }}\n"
        );

        var result = await new SilentSourceWorld().Compile(text, null);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(NoService("permits", who, right, service, other), warning.Message);
        Assert.Equal($"layers.permits.access.{who}", warning.Path);
        Assert.Equal(AccessErrorTests.Where(text, $"{who}: {right}", "  permits:"), (warning.Line, warning.Column));
    }

    [Fact]
    public async Task All_on_a_layer_with_one_service_is_no_warning()
    {
        var text = CityMaps.Replace(
            "    access: { planning: all }\n",
            "    services: [wms]\n    access: { planning: all }\n"
        );

        var result = await new SilentSourceWorld().Compile(text, null);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Empty(result.Warnings);
    }
}
