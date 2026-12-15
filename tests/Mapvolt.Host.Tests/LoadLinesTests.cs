using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.LoadRig;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The lines at every load of the document: its warnings, the public layers, the line of the file of keys, the keys
/// whose client the document does not name, and the warning for plain HTTP while clients exist. The start is the only
/// load so far. A later round that only switches layers on or off is no load.
/// </summary>
public sealed class LoadLinesTests
{
    private const string Planning = "planning";

    // lakes, parks and roads, in this order.
    private const string Document = LoopRig.Document;

    private static readonly TestKey P = TestKey.Make(new Random(9101));
    private static readonly TestKey S = TestKey.Make(new Random(9102));
    private static readonly TestKey R = TestKey.Make(new Random(9103));

    private static (string, LayerRights)[] Only(string who, LayerRights what = LayerRights.All) => [(who, what)];

    /// <summary>Roads are public; lakes and parks are for planning alone.</summary>
    private static readonly Func<Snapshot, Snapshot> RoadsPublic = Restrict(
        [Planning],
        ("lakes", Only(Planning)),
        ("parks", Only(Planning)),
        ("roads", Only(LayerDefinition.Public))
    );

    private static string WithUrl(string url) =>
        Document.Replace("version: 1\n", $"version: 1\nserver:\n  public_url: {url}\n", StringComparison.Ordinal);

    private static string[] PublicLines(LoadRig rig) =>
        [.. rig.Lines.Where(l => l.Text.StartsWith("Public layers: ", StringComparison.Ordinal)).Select(l => l.Text)];

    private static string Shown(LoadRig rig) =>
        "Lines of the load:\n" + string.Join('\n', rig.Lines.Select(l => $"{l.Level}: {l.Text}"));

    /// <summary>The warnings of the second load that the first did not have.</summary>
    private static string[] More(LoadRig first, LoadRig second) => [.. second.Warnings.Except(first.Warnings)];

    /// <summary>When every layer is public, the line says so instead of naming them.</summary>
    [Fact]
    public async Task Without_clients_every_layer_is_public_and_the_line_says_all()
    {
        await using var rig = await StartAsync(Document);

        Assert.True(PublicLines(rig) is ["Public layers: all (3 of 3)"], Shown(rig));
        Assert.Single(rig.Lines, l => l.Level == LogLevel.Information && l.Text.StartsWith("Public layers: "));
    }

    [Fact]
    public async Task With_clients_and_every_layer_public_the_line_says_all()
    {
        await using var rig = await StartAsync(
            Document,
            restrict: Restrict(
                [Planning],
                ("lakes", Only(LayerDefinition.Public, LayerRights.Map)),
                ("parks", Only(LayerDefinition.Public, LayerRights.Features))
            ),
            answer: l => l.Source == "city" ? LoopRig.Silent(l) : LoopRig.Fits(l)
        );

        Assert.True(PublicLines(rig) is ["Public layers: all (3 of 3)"], Shown(rig));
    }

    [Fact]
    public async Task With_clients_the_line_names_the_public_layers_and_counts_all()
    {
        await using var rig = await StartAsync(Document, restrict: RoadsPublic);

        Assert.True(PublicLines(rig) is ["Public layers: roads (1 of 3)"], Shown(rig));
    }

    /// <summary>A layer that is public for one kind is public; one that cannot be drawn now still counts.</summary>
    [Fact]
    public async Task A_layer_public_for_one_kind_and_a_layer_that_is_off_are_public_layers()
    {
        await using var rig = await StartAsync(
            Document,
            restrict: Restrict(
                [Planning],
                ("lakes", Only(Planning)),
                ("parks", Only(LayerDefinition.Public, LayerRights.Features)),
                ("roads", Only(LayerDefinition.Public, LayerRights.Map))
            ),
            answer: l => l.Source == "city" ? LoopRig.Silent(l) : LoopRig.Fits(l)
        );

        Assert.Equal(["lakes", "roads"], rig.State.Current!.Unavailable.Select(l => l.Definition.Name));
        Assert.True(PublicLines(rig) is ["Public layers: parks, roads (2 of 3)"], Shown(rig));
    }

    [Fact]
    public async Task With_nothing_public_the_line_counts_none_and_names_none()
    {
        await using var rig = await StartAsync(
            Document,
            restrict: Restrict(
                [Planning],
                ("lakes", Only(Planning)),
                ("parks", Only(Planning)),
                ("roads", Only(Planning))
            )
        );

        var line = Assert.Single(PublicLines(rig));
        Assert.EndsWith(" (0 of 3)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("lakes", line, StringComparison.Ordinal);
        Assert.DoesNotContain("parks", line, StringComparison.Ordinal);
        Assert.DoesNotContain("roads", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_load_repeats_the_line_of_the_file_of_keys()
    {
        var keys = KeyRig.Content(P.Line(), R.Line(more: ",\"revoked\":\"2026-12-15\""));
        await using var rig = await StartAsync(Document, keys, RoadsPublic);

        Assert.True(
            rig.Lines.Count(l =>
                l == (LogLevel.Information, "keys read: 1 valid (planning 1), 1 revoked, 0 expired, 0 damaged")
            ) == 1,
            Shown(rig)
        );
    }

    [Fact]
    public async Task Without_a_file_of_keys_the_load_writes_no_line_about_keys()
    {
        await using var rig = await StartAsync(Document, restrict: RoadsPublic);

        Assert.DoesNotContain(rig.Lines, l => l.Text.StartsWith("keys read", StringComparison.Ordinal));
    }

    /// <summary>A valid key of a client that the document does not name: one more warning, which names that client.</summary>
    [Fact]
    public async Task A_valid_key_without_its_client_is_one_warning_that_names_the_client()
    {
        await using var named = await StartAsync(Document, KeyRig.Content(P.Line()), RoadsPublic);
        await using var stranger = await StartAsync(
            Document,
            KeyRig.Content(P.Line(), S.Line("surveyors")),
            RoadsPublic
        );

        var more = More(named, stranger);
        Assert.True(more.Length == 1, Shown(stranger));
        Assert.Contains("surveyors", more[0], StringComparison.Ordinal);
        Assert.DoesNotContain(S.Key, more[0], StringComparison.Ordinal);
        Assert.DoesNotContain(S.Hash, more[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keys_whose_clients_all_exist_and_revoked_keys_of_a_lost_client_give_no_warning()
    {
        await using var none = await StartAsync(Document, restrict: RoadsPublic);
        await using var named = await StartAsync(Document, KeyRig.Content(P.Line()), RoadsPublic);
        await using var revoked = await StartAsync(
            Document,
            KeyRig.Content(P.Line(), R.Line("oldoffice", ",\"revoked\":\"2026-12-01\"")),
            RoadsPublic
        );

        Assert.True(More(none, named).Length == 0, Shown(named));
        Assert.True(More(named, revoked).Length == 0, Shown(revoked));
    }

    /// <summary>Without clients every key is without its client: the keys wait for a document that names them.</summary>
    [Fact]
    public async Task Without_clients_a_valid_key_is_a_key_without_its_client()
    {
        await using var none = await StartAsync(Document);
        await using var keys = await StartAsync(Document, KeyRig.Content(P.Line()));

        var more = More(none, keys);
        Assert.True(more.Length == 1, Shown(keys));
        Assert.Contains(Planning, more[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://maps.example.org/gis")]
    [InlineData("HTTP://maps.example.org/gis")]
    public async Task With_clients_a_missing_or_plain_public_url_is_one_more_warning(string? url)
    {
        await using var safe = await StartAsync(WithUrl("https://maps.example.org/gis"), restrict: RoadsPublic);
        await using var plain = await StartAsync(url is null ? Document : WithUrl(url), restrict: RoadsPublic);

        var more = More(safe, plain);
        Assert.True(more.Length == 1, Shown(plain));
        Assert.Contains("public_url", more[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_clients_plain_HTTP_gives_no_warning()
    {
        await using var safe = await StartAsync(WithUrl("https://maps.example.org/gis"));
        await using var plain = await StartAsync(WithUrl("http://maps.example.org/gis"));
        await using var missing = await StartAsync(Document);

        Assert.Empty(More(safe, plain));
        Assert.Empty(More(safe, missing));
    }

    /// <summary>A layer that can be drawn again changes the snapshot, not the document: no lines of a load.</summary>
    [Fact]
    public async Task A_round_that_switches_a_layer_on_is_no_load()
    {
        await using var rig = await StartAsync(
            Document,
            KeyRig.Content(P.Line(), S.Line("surveyors")),
            RoadsPublic,
            l => l.Source == "city" ? LoopRig.Silent(l) : LoopRig.Fits(l),
            keepRunning: true
        );
        var atStart = rig.Lines.Length;
        Assert.True(PublicLines(rig).Length == 1, Shown(rig));

        rig.Answer = LoopRig.Fits;
        await rig.LastRoundAsync("can be drawn now");

        Assert.Empty(rig.State.Current!.Unavailable);
        Assert.Equal([Planning], rig.State.Current.Clients);
        var after = rig.Lines[atStart..];
        Assert.True(
            after is [(LogLevel.Information, var only)] && only.EndsWith("can be drawn now: lakes, roads."),
            Shown(rig)
        );
    }
}
