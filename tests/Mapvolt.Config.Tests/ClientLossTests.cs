using Mapvolt.Core;
using static Mapvolt.Config.Tests.LossWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// What clients could use before a change and cannot use after it. Somebody can use the maps or the features of a layer
/// if the service is on and <see cref="LayerDefinition.RightsOf"/> gives the right.
/// </summary>
public sealed class ClientLossTests
{
    private const string One = "styles: { default: { rules: [{ fill: '#102030' }] } }";
    private const string Two =
        "styles: { default: { rules: [{ fill: '#102030' }] }, outline: { rules: [{ fill: '#405060' }] } }";

    // Clients and the layer roads before, the same after, and what is lost. Without clients everybody may do all.
    private const string Changes = """
        layer
        | | | - | layer roads
        | $2 | | - | layer roads
        city | services: [wms], access: { public: map } | city | services: [wms], access: { city: features } | layer roads
        city | services: [wms], access: { city: features } | city | - |
        a service
        | | | services: [wms] | service roads Features
        | | | services: [wfs] | service roads Map
        | $2 | | services: [wfs], $1 | service roads Map
        | | | services: [wms], properties: [id] | service roads Features
        city | access: { public: map } | city | services: [wms], access: { public: map } |
        everybody without a key
        city | access: { public: all, city: all } | city | access: { public: features, city: all } | right roads public Map
        | | city | access: { city: all } | right roads public Map; right roads public Features
        city | access: { public: all } | city | services: [wms], access: { public: features, city: map } | service roads Features; right roads public Map
        city | services: [wms], access: { public: all } | city | services: [wms], access: { public: map } |
        one client
        city | access: { public: map, city: all } | city | access: { public: map } | right roads city Features
        city, portal | access: { public: all } | city, portal | access: { public: map, city: features } | right roads public Features
        city, portal | access: { public: map, city: all, portal: all } | city | access: { public: map, city: all } | client portal
        portal | access: { portal: all } | city | access: { city: all } | client portal
        portal | services: [wms], access: { portal: map } | city | services: [wms], access: { city: features } | client portal; layer roads
        no clients any more: a key is ignored, and everybody may do all
        portal | access: { portal: all } | | |
        portal | access: { portal: all } | | services: [wms] | service roads Features
        a style
        | $2 | | $1 | style roads outline
        city | access: { public: features }, $2 | city | access: { public: features }, $1 |
        a column
        | properties: [name, height] | | properties: [name] | column roads height
        | | | properties: [id] | column roads name; column roads height
        city | access: { public: map } | city | access: { public: map }, properties: [id] |
        """;

    public static TheoryData<string> Rows =>
        [.. Changes.Split('\n').Where(l => l.Contains('|', StringComparison.Ordinal))];

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Each_loss_is_named_once_and_nothing_else_is(string change)
    {
        var cells = change.Replace("$1", One).Replace("$2", Two).Split('|', StringSplitOptions.TrimEntries);
        var before = await OfAsync(cells[0], [$"roads: {cells[1]}"]);
        var after = await OfAsync(cells[2], cells[3] == "-" ? [] : [$"roads: {cells[3]}"]);

        Assert.Equal(cells[4].Split("; ", StringSplitOptions.RemoveEmptyEntries).Order(), Lost(before, after).Order());
    }

    // The change lines show these. A client still gets an answer to every request, with other content.
    private const string Harmless = """
        filter: { name: a }, $2
        styles: { default: { rules: [{ when: { name: a }, fill: '#102030' }] }, outline: { rules: [{ fill: '#405060' }] } }
        styles: { default: { rules: [{ scale: { to: 5000 }, fill: '#102030' }] }, outline: { rules: [{ scale: { from: 1, to: 2 }, fill: '#405060' }] } }
        styles: { outline: { rules: [{ fill: '#405060' }] }, default: { rules: [{ fill: '#102030' }] } }
        title: Other, extent: [0, 0, 1, 1], properties: [height, name, id], $2
        """;

    /// <summary>Among them a changed scale, also one at which almost nothing is drawn any more.</summary>
    [Fact]
    public async Task A_change_of_what_is_drawn_or_said_is_no_loss()
    {
        const string Server =
            "server: { title: Other, cors: ['https://a.example'], crs: ['EPSG:3857'] }\n"
            + "limits: { picture_side: 64, page_features: 1 }\nwfs: { namespace: 'urn:example:other' }\n";
        var before = await OfAsync("", [$"roads: {Two}"]);
        foreach (var body in Harmless.Split('\n'))
        {
            var after = await OfAsync("", [$"roads: {body.Replace("$2", Two)}"], server: Server);

            Assert.Empty(Lost(before, after));
            Assert.Empty(Lost(after, before));
        }
    }

    /// <summary>All rights of everybody and of one client, before and after.</summary>
    [Fact]
    public async Task A_client_is_named_only_for_what_everybody_has_not_lost_as_well()
    {
        var one = await OfAsync("city", ["roads: access: { public: all }"]);
        Snapshot Of(int everybody, int client) =>
            one.With("roads", l =>
                l with
                {
                    Access = LayerRightsTests.Access($"public: {(LayerRights)everybody}, city: {(LayerRights)client}"),
                }
            );

        for (var i = 0; i < 256; i++)
        {
            var (all, client, allAfter, clientAfter) = (i & 3, (i >> 2) & 3, (i >> 4) & 3, i >> 6);
            List<string> expected = [];
            foreach (var right in new[] { LayerRights.Map, LayerRights.Features })
            {
                var lost = all & ~allAfter & (int)right;
                var more = (all | client) & ~(allAfter | clientAfter) & ~lost & (int)right;
                expected.AddRange(lost > 0 ? [$"right roads public {right}"] : []);
                expected.AddRange(more > 0 ? [$"right roads city {right}"] : []);
            }
            if (expected.Count > 0 && (allAfter | clientAfter) == 0)
            {
                expected = ["layer roads"];
            }

            var said = Lost(Of(all, client), Of(allAfter, clientAfter));
            Assert.True(expected.Order().SequenceEqual(said.Order()), $"Case {i}: {string.Join("; ", said)}");
        }
    }

    /// <summary>The document says the same, but the table has changed since the last start.</summary>
    [Fact]
    public async Task A_column_that_only_the_table_has_lost_is_named()
    {
        var before = await OfAsync("", ["roads: "]);
        var after = await OfAsync("", ["roads: "], _ => ["id", "Name", "new"]); // another case is another name

        Assert.Equal(["column roads name", "column roads height"], Lost(before, after));
    }

    /// <summary>A layer that is off has rights and styles, but nobody knows its columns.</summary>
    [Fact]
    public async Task A_layer_that_is_off_is_compared_without_its_columns()
    {
        var before = await OfAsync("", [$"roads: {Two}"]);
        var after = await OfAsync("", [$"roads: {One}, services: [wms, wfs]"], _ => ["id"]);

        Assert.Equal(["style roads outline"], Lost(before.Off("roads"), after));
        Assert.Equal(["style roads outline"], Lost(before, after.Off("roads")));
        Assert.Empty(Lost(before, before.Off("roads")));
        Assert.Equal(["layer roads"], Lost(before.Off("roads"), await OfAsync("", [])));
        Assert.Equal(["service roads Map"], Lost(before.Off("roads"), await OfAsync("", ["roads: services: [wfs]"])));
    }

    /// <summary>A layer that names its columns in properties says them also while it is off.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_column_that_properties_no_longer_name_is_lost_while_the_layer_is_off(bool before, bool after)
    {
        static async Task<Snapshot> Roads(string body, bool isOff)
        {
            var snapshot = await OfAsync("", [$"roads: {body}"]);
            return isOff ? snapshot.Off("roads") : snapshot;
        }
        var was = await Roads("properties: [name, height]", before);

        Assert.Equal(["column roads height"], Lost(was, await Roads("properties: [name]", after)));
        Assert.Empty(Lost(was, await Roads("properties: [height, name, id]", after)));
        // Without properties the table says the columns, and nobody knows them while the layer is off.
        Assert.Empty(Lost(was, await Roads("", after)));
        string[] known = before ? [] : ["column roads id", "column roads height"];
        Assert.Equal(known, Lost(await Roads("", before), await Roads("properties: [name]", after)));
    }

    [Fact]
    public async Task Systems_come_first_then_clients_then_the_layers_in_their_old_order()
    {
        var old = new Crs("EPSG:5254", false, false, 1, new Box(0, 0, 1, 1));
        const string All = "access: { public: all }";
        var before = await OfAsync("portal, city", [$"z: {All}, {Two}", $"off: {All}", $"a: {All}", $"m: {All}"]);
        string[] later = [$"m: {All}, properties: [id, name]", "a: access: { public: map }", $"z: {All}, {One}"];
        var after = await OfAsync("city", later);
        const string Expected =
            "crs EPSG:5254; client portal; style z outline; layer off; right a public Features; column m height";
        var expected = Expected.Split("; ");

        Assert.Equal(expected, Lost(before with { PublishedCrs = [old, .. before.PublishedCrs] }, after));
        Assert.Equal(expected[1..], Lost(before.Off("off"), after)); // off, but still in its place
    }

    /// <summary>A snapshot does not keep the order of its clients, so they are sorted by name, letter by letter.</summary>
    [Fact]
    public async Task Clients_come_in_the_order_of_their_names()
    {
        string[] sorted = ["B", "Zebra", "_x", "a", "b-1", "b_1", "client10", "client9", "z"];
        var all = string.Join(", ", sorted.Reverse());
        var rights = string.Join(", ", sorted.Select(n => $"{n}: all"));
        var before = await OfAsync($"{all}, stays", [$"roads: access: {{ public: map, {rights}, stays: all }}"]);

        var gone = await OfAsync("stays", ["roads: access: { public: map, stays: all }"]);
        var closed = await OfAsync($"{all}, stays", ["roads: access: { public: map, stays: all }"]);

        Assert.Equal(sorted.Select(n => $"client {n}"), Lost(before, gone));
        Assert.Equal(sorted.Select(n => $"right roads {n} Features"), Lost(before, closed));
    }

    /// <summary>
    /// WFS offers a layer only if its table has a key, so a table that has lost its key gives no features any more. While
    /// the layer is off nobody knows its key, and WFS goes on offering it.
    /// </summary>
    [Fact]
    public async Task A_table_that_loses_its_key_loses_its_features()
    {
        static Task<Snapshot> Table(string body, params string[] columns) =>
            OfAsync("", [$"roads: {body}"], _ => columns);
        const string Wfs = "services: [wfs]";
        var (with, without) = (await Table("", "id", "name"), await Table("", "name"));

        Assert.Equal(["service roads Features"], Lost(with, without)); // and no line for its column
        Assert.Equal(["layer roads"], Lost(await Table(Wfs, "id", "name"), await Table(Wfs, "name")));
        Assert.Equal(["service roads Features"], Lost(with.Off("roads"), without));
        Assert.Empty(Lost(with, without.Off("roads")));

        // Without a key before, there were no features to lose.
        Assert.Empty(Lost(without, with));
        Assert.Empty(Lost(without, await Table("", "other")));
        Assert.Empty(Lost(without, await Table("services: [wms]", "name")));
        Assert.Empty(Lost(await Table(Wfs, "name"), await OfAsync("", [])));
    }
}
