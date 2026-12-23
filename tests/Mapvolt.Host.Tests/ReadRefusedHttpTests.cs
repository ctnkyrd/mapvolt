using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mapvolt.Core;
using Mapvolt.Testing;
using Microsoft.Extensions.Logging;
using Npgsql;
using Server = Mapvolt.Host.Tests.ConditionRefusedHttpTests.Server;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A table that changes under a running server, so that PostgreSQL refuses the read of the old statement. The map or
/// page is 503, the source is not blamed in the health, and the loop inspects the layer again within one pace of 5 s.
/// Then the layer is drawn again, or switched off with one warning when its table no longer fits it. An error raised
/// inside a function is no stale layer: it keeps the behaviour of today. The real PostGIS source, the WMS, the WFS and
/// the health are wired as the host wires them, with the loop on a clock that the test moves.
/// </summary>
public sealed class ReadRefusedHttpTests : IClassFixture<ReadRefusedHttpTests.Database>
{
    private const string Schema = "read_refused_tests";

    private static string Changed(string layer) =>
        $"Source city, layer {layer}: the table has changed since the configuration was loaded. "
        + "Ask the operator to check it.";

    /// <summary>The text while a refusal is held, after an inspection found the table unchanged.</summary>
    private static string Missing(string layer) =>
        $"Source city, layer {layer}: the database says that a function or operator for this layer is missing or not "
        + "visible to this server. The table has not changed. Trying again does not help until the operator has fixed "
        + "it. Ask the operator to check the log.";

    private const string Off =
        "Layer parcels cannot be drawn now, so no map was drawn. It does not fit its table any more; the operator has "
        + "to check it. Try again later, or ask without this layer.";

    private const string NoLongerFits =
        "Layer parcels no longer fits what was known of its table. It is inspected again.";

    private const string Ready = """{"status":"ready"}""";

    private const string Blue = "#1040c0";
    private const string Red = "#c04010";

    private static string Document(string layers) => $$"""
        version: 1
        limits: { deadline: 20s }
        sources:
          city: { type: postgis, connection: "env:{{TestDatabase.Variable}}" }
        layers:
        {{layers}}
        """;

    private static string Parcels(string more) => $"  parcels: {{ source: city, table: {Schema}.parcels, {more} }}";

    private static string Rules(string rules) => $"styles: {{ default: {{ rules: [ {rules} ] }} }}";

    private const string Inside = "3640000,4844000,3651000,4858000";
    private const string Wide = "3590000,4780000,3700000,4920000";

    private static string GetMap(string layers = "parcels", string box = Inside) =>
        $"/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={layers}&STYLES=&CRS=EPSG:3857&BBOX={box}"
        + "&WIDTH=64&HEIGHT=64&FORMAT=image/png";

    private static string GetFeature(string typeName = "parcels", string more = "") =>
        $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES={typeName}{more}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Two squares side by side that cover the map: kind 'a' in the west, 'b' in the east. Both have the day 2024-05-31
    /// and note 'x', and note is the last column. A road runs through both.
    /// </summary>
    private static Task CreateAsync() =>
        Database.RunAsync(
            $"""
            DROP TABLE IF EXISTS {Schema}.parcels, {Schema}.roads; DROP TYPE IF EXISTS {Schema}.kind;
            CREATE TYPE {Schema}.kind AS ENUM ('a', 'b');
            CREATE TABLE {Schema}.parcels (id int PRIMARY KEY, kind text, day date, geom geometry(Polygon, 4326), note text);
            INSERT INTO {Schema}.parcels VALUES
              (1, 'a', '2024-05-31', 'SRID=4326;POLYGON((32 39.5, 32.75 39.5, 32.75 40.5, 32 40.5, 32 39.5))', 'x'),
              (2, 'b', '2024-05-31', 'SRID=4326;POLYGON((32.75 39.5, 33.5 39.5, 33.5 40.5, 32.75 40.5, 32.75 39.5))', 'x');
            CREATE TABLE {Schema}.roads (id int PRIMARY KEY, geom geometry(LineString, 4326));
            INSERT INTO {Schema}.roads VALUES (1, 'SRID=4326;LINESTRING(32 40, 33.5 40)');
            """
        );

    private static Task ToEnumAsync() =>
        Database.RunAsync(
            $"ALTER TABLE {Schema}.parcels ALTER COLUMN kind TYPE {Schema}.kind USING kind::{Schema}.kind"
        );

    private static string ExceptionText(string xml) =>
        XDocument
            .Parse(xml)
            .Root!.Elements()
            .Single(e => e.Name.LocalName == "Exception")
            .Elements()
            .Single(e => e.Name.LocalName == "ExceptionText")
            .Value;

    private static string ServiceException(string xml) =>
        XDocument.Parse(xml).Root!.Elements().Single(e => e.Name.LocalName == "ServiceException").Value.Trim();

    /// <summary>503 with the text of a table that has changed and the id of the request that the warning names.</summary>
    private static void AssertChanged(ConditionRefusedHttpTests.Answer map, string layer = "parcels")
    {
        Assert.True(map.Status == 503, $"GetMap after the table changed: {map}");
        Assert.Equal(["5"], map.Values("Retry-After"));
        Assert.Equal(["no-store"], map.Values("Cache-Control"));
        Assert.Matches($"^{Regex.Escape(Changed(layer))} Request id: [^ ]+$", ServiceException(map.Text));
    }

    /// <summary>
    /// 503 with the text of a missing function and the id of the request. The one warning since <paramref name="from"/>
    /// has the same id and the message of PostgreSQL, which names the operator and its types. The client sees neither.
    /// </summary>
    private static void AssertHeld(Server host, int from, ConditionRefusedHttpTests.Answer answer, string category)
    {
        Assert.True(answer.Status == 503, $"The refusal that is held: {answer}");
        Assert.Equal(["5"], answer.Values("Retry-After"));
        Assert.Equal(["no-store"], answer.Values("Cache-Control"));
        var text = category == Wms ? ServiceException(answer.Text) : ExceptionText(answer.Text);
        var match = Regex.Match(text, $"^{Regex.Escape(Missing("parcels"))} Request id: ([^ ]+)$");
        Assert.True(match.Success, $"The text of the refusal that is held: {text}");

        var warning = Assert.Single(Lines(host, from, category, LogLevel.Warning));
        Assert.Contains(match.Groups[1].Value, warning.Text, StringComparison.Ordinal);
        var cause = Cause(warning);
        Assert.Equal("42883", cause.SqlState);
        Assert.Contains($"{Schema}.kind", cause.MessageText, StringComparison.Ordinal);
        Assert.DoesNotContain("kind", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("does not exist", answer.Text, StringComparison.Ordinal);
    }

    /// <summary>The colour of a pixel in the west square and one in the east square.</summary>
    private static (string West, string East) Colours(ConditionRefusedHttpTests.Answer map)
    {
        Assert.True(map.Status == 200, $"GetMap: {map}");
        using var picture = SkiaSharp.SKBitmap.Decode(map.Bytes);
        return (Hex(picture.GetPixel(10, 32)), Hex(picture.GetPixel(54, 32)));

        static string Hex(SkiaSharp.SKColor c) => c.Alpha == 255 ? $"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}" : "none";
    }

    private static async Task AssertHealthAsync(Server host, string expected)
    {
        var health = await host.GetAsync("/health/ready");
        Assert.Equal((200, expected), (health.Status, health.Text));
    }

    private static (LogLevel Level, string Category, string Text, Exception? Error)[] Lines(
        Server host,
        int from,
        string category,
        LogLevel? level = null
    ) => [.. host.Log.Lines[from..].Where(l => l.Category == category && (level is null || l.Level == level))];

    private const string Wms = "Mapvolt.Protocols.Wms.WmsHandler";
    private const string Wfs = "Mapvolt.Protocols.Wfs.WfsHandler";
    private static readonly string Loop = typeof(SnapshotLoader).FullName!;

    private static PostgresException Cause((LogLevel Level, string Category, string Text, Exception? Error) line)
    {
        for (var error = line.Error; error is not null; error = error.InnerException)
        {
            if (error is PostgresException postgres)
            {
                return postgres;
            }
        }
        throw new Xunit.Sdk.XunitException($"The warning has no error of PostgreSQL: {line.Text}");
    }

    /// <summary>The loop rests 5 s from the end of its first round, at 0 s, and then inspects the layer.</summary>
    private static async Task RoundAsync(Server host, Func<bool> done, string what)
    {
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(SnapshotLoader.RetryEvery), "the loop is woken");
        host.Clock.Advance(SnapshotLoader.RetryEvery);
        await LoopRig.UntilAsync(done, what);
    }

    /// <summary>
    /// Until the round that inspected the layer is over. A stale name given here wakes the loop at once, so once the
    /// round is over it rests 5 s on the clock. The name stays pending: a test that calls this does not move the clock
    /// again, so that next round never comes.
    /// </summary>
    private static async Task RoundOverAsync(Server host, string layer = "parcels")
    {
        host.State.LayerStale(layer);
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(SnapshotLoader.RetryEvery), "the end of the round");
    }

    [Fact]
    public async Task A_column_that_becomes_an_enum_under_an_order_is_503_then_inspected_once_and_switched_off()
    {
        await CreateAsync();
        var layer = Parcels(Rules($$"""{ when: { kind: { gt: a } }, fill: "{{Blue}}" }"""));
        await using var host = await Server.StartAsync(Document(layer));
        Assert.Equal(200, (await host.GetAsync(GetMap())).Status);

        await ToEnumAsync();
        var mark = host.Log.Lines.Length;
        AssertChanged(await host.GetAsync(GetMap()));

        var warning = Assert.Single(Lines(host, mark, Wms, LogLevel.Warning));
        Assert.Equal("42883", Cause(warning).SqlState);
        Assert.True(host.State.Works("city"));
        await AssertHealthAsync(host, Ready);

        await RoundAsync(host, () => host.State.Current!.Unavailable.Any(), "parcels is switched off");
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(TimeSpan.FromSeconds(60)), "the pace of misfits");
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));
        Assert.Equal(
            [
                (LogLevel.Information, NoLongerFits),
                (
                    LogLevel.Warning,
                    "Configuration: m.yaml:6:3: layers.parcels: Layer parcels, style default, rule 1: A condition is "
                        + "not valid: column kind (kind) has no order, so it can only be equal or not equal, or one of "
                        + "a list."
                ),
            ],
            Lines(host, mark, Loop).Select(l => (l.Level, l.Text))
        );

        var off = host.Log.Lines.Length;
        var map = await host.GetAsync(GetMap());
        Assert.True(map.Status == 503, $"GetMap of a layer that is off: {map}");
        Assert.Equal(Off, ServiceException(map.Text));
        Assert.Empty(Lines(host, off, Wms, LogLevel.Warning));
        await AssertHealthAsync(host, """{"status":"degraded","unavailable_layers":1}""");
    }

    [Fact]
    public async Task A_filter_column_that_becomes_text_is_503_until_the_round_gives_its_new_facts()
    {
        await CreateAsync();
        var layer = Parcels($$"""filter: { day: "2024-05-31" }, {{Rules($"{{ fill: \"{Blue}\" }}")}}""");
        await using var host = await Server.StartAsync(Document(layer));
        var drawn = await host.GetAsync(GetMap());
        Assert.Equal((Blue, Blue), Colours(drawn));

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels ALTER COLUMN day TYPE text");
        var mark = host.Log.Lines.Length;
        var before = host.State.Current;
        AssertChanged(await host.GetAsync(GetMap()));
        await AssertHealthAsync(host, Ready);

        await RoundAsync(host, () => !ReferenceEquals(before, host.State.Current), "parcels with its new facts");
        var again = await host.GetAsync(GetMap());
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));

        Assert.True(again.Status == 200, $"GetMap after the round: {again}");
        Assert.Equal(drawn.Bytes, again.Bytes);
        Assert.Equal(
            AttributeType.Text,
            host.State.Current!.Layers["parcels"].Facts.Columns.Single(c => c.Name == "day").Type
        );
        await AssertHealthAsync(host, Ready);
        Assert.Equal([(LogLevel.Information, NoLongerFits)], Lines(host, mark, Loop).Select(l => (l.Level, l.Text)));
    }

    [Fact]
    public async Task A_column_that_becomes_an_enum_under_equal_is_503_until_the_round_learns_its_type()
    {
        await CreateAsync();
        var layer = Parcels(Rules($$"""{ when: { kind: a }, fill: "{{Blue}}" }, { fill: "{{Red}}" }"""));
        await using var host = await Server.StartAsync(Document(layer));
        Assert.Equal((Blue, Red), Colours(await host.GetAsync(GetMap())));

        await ToEnumAsync();
        var before = host.State.Current;
        AssertChanged(await host.GetAsync(GetMap()));
        await AssertHealthAsync(host, Ready);

        await RoundAsync(host, () => host.InspectedAt("parcels").Length == 2, "parcels is inspected again");
        await RoundOverAsync(host); // the clock is not moved again
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));

        Assert.Same(before, host.State.Current);
        Assert.Equal((Blue, Red), Colours(await host.GetAsync(GetMap())));
        await AssertHealthAsync(host, Ready);
    }

    [Fact]
    public async Task A_column_dropped_and_added_back_before_the_round_is_drawn_again_at_once()
    {
        await CreateAsync();
        var rules = Rules($$"""{ when: { note: x }, fill: "{{Red}}" }, { fill: "{{Blue}}" }""");
        await using var host = await Server.StartAsync(Document(Parcels($"extent: [32, 39.5, 33.5, 40.5], {rules}")));
        Assert.Equal((Red, Red), Colours(await host.GetAsync(GetMap())));
        var before = host.State.Current;
        var mark = host.Log.Lines.Length;

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels DROP COLUMN note");
        AssertChanged(await host.GetAsync(GetMap()));
        await AssertHealthAsync(host, Ready);

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels ADD COLUMN note text");
        Assert.Equal((Blue, Blue), Colours(await host.GetAsync(GetMap())));
        Assert.Equal([0.0], host.InspectedAt("parcels"));

        await RoundAsync(host, () => host.InspectedAt("parcels").Length == 2, "parcels is inspected again");
        await RoundOverAsync(host); // the clock is not moved again
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));
        Assert.Same(before, host.State.Current);
        Assert.Equal([(LogLevel.Information, NoLongerFits)], Lines(host, mark, Loop).Select(l => (l.Level, l.Text)));
        await AssertHealthAsync(host, Ready);
    }

    [Fact]
    public async Task In_a_map_of_two_layers_only_the_changed_one_is_named_and_inspected()
    {
        await CreateAsync();
        var roads =
            $"  roads: {{ source: city, table: {Schema}.roads, "
            + Rules("""{ scale: { to: 1000000 }, stroke: { color: "#000000", width: 2 } }""")
            + " }";
        var parcels = Parcels(Rules($$"""{ when: { kind: a }, fill: "{{Blue}}" }, { fill: "{{Red}}" }"""));
        await using var host = await Server.StartAsync(Document($"{roads}\n{parcels}"));
        var mark = host.Log.Lines.Length;

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels DROP COLUMN kind");
        AssertChanged(await host.GetAsync(GetMap("roads,parcels")));
        AssertChanged(await host.GetAsync(GetMap("roads,parcels", Wide))); // roads is out of scale there
        Assert.Equal(200, (await host.GetAsync(GetMap("roads"))).Status);

        await RoundAsync(host, () => host.State.Current!.Unavailable.Any(), "parcels is switched off");
        await LoopRig.UntilAsync(() => host.Clock.Waits.Contains(TimeSpan.FromSeconds(60)), "the pace of misfits");

        Assert.Equal(
            [NoLongerFits],
            Lines(host, mark, Loop, LogLevel.Information).Select(l => l.Text).Where(t => t.Contains("no longer fits"))
        );
        Assert.Equal([0.0], host.InspectedAt("roads"));
        Assert.Equal(200, (await host.GetAsync(GetMap("roads"))).Status);
    }

    [Fact]
    public async Task A_dropped_column_of_a_page_is_503_until_the_round_gives_facts_without_it()
    {
        await CreateAsync();
        await using var host = await Server.StartAsync(Document(Parcels(Rules($$"""{ fill: "{{Blue}}" }"""))));
        Assert.Contains("note", (await host.GetAsync(GetFeature())).Text);
        var before = host.State.Current;

        await Database.RunAsync($"ALTER TABLE {Schema}.parcels DROP COLUMN note");
        var mark = host.Log.Lines.Length;
        for (var request = 0; request < 2; request++)
        {
            var from = host.Log.Lines.Length;
            var answer = await host.GetAsync(GetFeature());
            Assert.True(answer.Status == 503, $"GetFeature after the column was dropped: {answer}");
            Assert.Equal(["5"], answer.Values("Retry-After"));
            var exception = XDocument.Parse(answer.Text).Root!.Elements().Single(e => e.Name.LocalName == "Exception");
            Assert.Equal("NoApplicableCode", exception.Attribute("exceptionCode")?.Value);
            Assert.Matches($"^{Regex.Escape(Changed("parcels"))} Request id: [^ ]+$", ExceptionText(answer.Text));
            Assert.Single(Lines(host, from, Wfs, LogLevel.Warning));
        }

        // The count names no column of the facts, so its answer is still right and no read is refused.
        var hits = await host.GetAsync(GetFeature(more: "&RESULTTYPE=hits"));
        Assert.True(hits.Status == 200, $"GetFeature with RESULTTYPE=hits after the column was dropped: {hits}");
        Assert.Equal("2", XDocument.Parse(hits.Text).Root!.Attribute("numberMatched")?.Value);
        await AssertHealthAsync(host, Ready);

        await RoundAsync(host, () => !ReferenceEquals(before, host.State.Current), "parcels without note");
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));
        var page = await host.GetAsync(GetFeature());
        var described = await host.GetAsync(
            "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType&TYPENAMES=parcels"
        );

        Assert.True(page.Status == 200, $"GetFeature after the round: {page}");
        Assert.DoesNotContain("note", page.Text);
        Assert.True(described.Status == 200, $"DescribeFeatureType after the round: {described}");
        Assert.Contains("kind", described.Text);
        Assert.DoesNotContain("note", described.Text);
        Assert.Equal([(LogLevel.Information, NoLongerFits)], Lines(host, mark, Loop).Select(l => (l.Level, l.Text)));
        await AssertHealthAsync(host, Ready);
    }

    /// <summary>
    /// The column goes text, enum, and text again before the round, which finds the table unchanged; then enum again. To
    /// the source the map's comparison now fails like a missing function: an inspection did not repair it. Its maps stay
    /// 503 and name no stale layer for 60 s from the report, whatever pages of the layer do in between, so the layer is
    /// inspected once a minute. Health lists the source after a refused map and not after a page that works, as on main.
    /// </summary>
    [Fact]
    public async Task A_latched_refusal_is_inspected_once_a_minute_whatever_pages_do()
    {
        await CreateAsync();
        var layer = Parcels(Rules($$"""{ when: { kind: a }, fill: "{{Blue}}" }, { fill: "{{Red}}" }"""));
        await using var host = await Server.StartAsync(Document(layer));
        Assert.Equal((Blue, Red), Colours(await host.GetAsync(GetMap())));
        var mark = host.Log.Lines.Length;
        int Reports() => Lines(host, mark, Loop).Count(l => l.Text == NoLongerFits);

        await ToEnumAsync();
        AssertChanged(await host.GetAsync(GetMap())); // reported at 0 s
        await AssertHealthAsync(host, Ready);
        await Database.RunAsync($"ALTER TABLE {Schema}.parcels ALTER COLUMN kind TYPE text USING kind::text");
        await RoundAsync(host, () => host.InspectionsEnded("parcels") == 2, "parcels is inspected at 5 s");
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));
        await ToEnumAsync();

        for (var second = 5; second <= 55; second += 5)
        {
            if (second > 5)
            {
                host.Clock.Advance(TimeSpan.FromSeconds(5));
            }
            var from = host.Log.Lines.Length;
            AssertHeld(host, from, await host.GetAsync(GetMap()), Wms);
            await AssertHealthAsync(host, """{"status":"degraded","sources":["city"]}""");
            var page = await host.GetAsync(GetFeature());
            Assert.True(page.Status == 200, $"GetFeature at {second} s: {page}");
            await AssertHealthAsync(host, Ready);
        }
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));
        Assert.Equal(1, Reports());

        host.Clock.Advance(TimeSpan.FromSeconds(5));
        AssertChanged(await host.GetAsync(GetMap())); // 60 s after the report: reported again
        await LoopRig.UntilAsync(() => host.InspectionsEnded("parcels") == 3, "parcels is inspected at 60 s");

        Assert.Equal([0.0, 5.0, 60.0], host.InspectedAt("parcels"));
        Assert.Equal(2, Reports());
        Assert.Equal((Blue, Red), Colours(await host.GetAsync(GetMap())));
        await AssertHealthAsync(host, Ready);
    }

    /// <summary>The same for pages, whose layer filter compares the column: changed, held for 60 s, and changed again.</summary>
    [Fact]
    public async Task A_page_that_is_refused_again_after_an_unchanged_inspection_says_that_the_table_has_not_changed()
    {
        await CreateAsync();
        var layer = Parcels($$"""filter: { kind: a }, {{Rules($"{{ fill: \"{Blue}\" }}")}}""");
        await using var host = await Server.StartAsync(Document(layer));
        Assert.Equal(200, (await host.GetAsync(GetFeature())).Status);

        await ToEnumAsync();
        AssertChangedPage(await host.GetAsync(GetFeature())); // reported at 0 s
        await Database.RunAsync($"ALTER TABLE {Schema}.parcels ALTER COLUMN kind TYPE text USING kind::text");
        await RoundAsync(host, () => host.InspectionsEnded("parcels") == 2, "parcels is inspected at 5 s");
        await ToEnumAsync();

        foreach (var more in new[] { "", "&RESULTTYPE=hits" })
        {
            var from = host.Log.Lines.Length;
            AssertHeld(host, from, await host.GetAsync(GetFeature(more: more)), Wfs);
        }
        Assert.Equal([0.0, 5.0], host.InspectedAt("parcels"));

        host.Clock.Advance(TimeSpan.FromSeconds(55));
        AssertChangedPage(await host.GetAsync(GetFeature())); // 60 s after the report: reported again
        await LoopRig.UntilAsync(() => host.InspectionsEnded("parcels") == 3, "parcels is inspected at 60 s");
        Assert.Equal(200, (await host.GetAsync(GetFeature())).Status);

        static void AssertChangedPage(ConditionRefusedHttpTests.Answer page)
        {
            Assert.True(page.Status == 503, $"GetFeature after the table changed: {page}");
            Assert.Matches($"^{Regex.Escape(Changed("parcels"))} Request id: [^ ]+$", ExceptionText(page.Text));
        }
    }

    /// <summary>
    /// The label of the view comes from a function whose table is dropped. PostgreSQL refuses the read inside the
    /// function, so no inspection can repair it: the source is marked as failing, as today, and the layer is not inspected
    /// again. The test wakes the loop itself for another layer, so that a round surely runs, and sees that the round
    /// leaves the view alone.
    /// </summary>
    [Fact]
    public async Task An_error_inside_a_function_wakes_no_round_and_the_health_names_the_source()
    {
        await Database.RunAsync(
            $"""
            DROP VIEW IF EXISTS {Schema}.labelled; DROP TABLE IF EXISTS {Schema}.base, {Schema}.names;
            CREATE TABLE {Schema}.names (id int PRIMARY KEY, name text);
            INSERT INTO {Schema}.names VALUES (1, 'one');
            CREATE TABLE {Schema}.base (id int PRIMARY KEY, geom geometry(Point, 4326));
            INSERT INTO {Schema}.base VALUES (1, 'SRID=4326;POINT(32.5 40)');
            CREATE OR REPLACE FUNCTION {Schema}.label(int) RETURNS text LANGUAGE plpgsql STABLE
              AS $$ BEGIN RETURN (SELECT name FROM {Schema}.names WHERE id = $1); END $$;
            CREATE VIEW {Schema}.labelled AS SELECT id, geom, {Schema}.label(id) AS label FROM {Schema}.base;
            """
        );
        string Layer(string name, string table) =>
            $"  {name}: {{ source: city, table: {Schema}.{table}, key: id, extent: [32, 39.5, 33.5, 40.5], "
            + Rules($$"""{ fill: "{{Blue}}" }""")
            + " }";
        await using var host = await Server.StartAsync(
            Document($"{Layer("labelled", "labelled")}\n{Layer("spare", "base")}")
        );
        Assert.Contains("one", (await host.GetAsync(GetFeature("labelled"))).Text);

        await Database.RunAsync($"DROP TABLE {Schema}.names");
        var mark = host.Log.Lines.Length;
        var page = await host.GetAsync(GetFeature("labelled"));

        Assert.True(page.Status == 503, $"GetFeature after the table of the function was dropped: {page}");
        const string Failed =
            "Source city, layer labelled: a function that the table or view calls failed in the database. "
            + "Ask the operator to check the log.";
        Assert.Matches($"^{Regex.Escape(Failed)} Request id: [^ ]+$", ExceptionText(page.Text));
        var cause = Cause(Assert.Single(Lines(host, mark, Wfs, LogLevel.Warning)));
        Assert.Equal(("42P01", 0), (cause.SqlState, cause.Position));
        await AssertHealthAsync(host, """{"status":"degraded","sources":["city"]}""");

        // The loop rests 5 s from its first round, then inspects what is pending: spare, and labelled if it were stale.
        host.State.LayerStale("spare");
        await RoundAsync(host, () => host.InspectedAt("spare").Length == 2, "spare is inspected again");
        await RoundOverAsync(host, "spare"); // the clock is not moved again

        Assert.Equal([0.0, 5.0], host.InspectedAt("spare"));
        Assert.Equal([0.0], host.InspectedAt("labelled"));
        Assert.Equal(
            ["Layer spare no longer fits what was known of its table. It is inspected again."],
            Lines(host, mark, Loop).Select(l => l.Text)
        );
    }

    /// <summary>The schema of these tests, made before the first and dropped after the last.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private const long RunLock = 7_203_114_015;

        private NpgsqlConnection? _run;

        public async ValueTask InitializeAsync()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
            {
                return; // every test skips
            }

            // No pool: closing ends the session and with it the lock that keeps a second run of these tests waiting.
            _run = new NpgsqlConnection(TestDatabase.ConnectionString() + ";Pooling=false");
            await _run.OpenAsync();
            await using var wait = new NpgsqlCommand($"SELECT pg_advisory_lock({RunLock})", _run)
            {
                CommandTimeout = 0,
            };
            await wait.ExecuteNonQueryAsync();
            await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema};");
        }

        public async ValueTask DisposeAsync()
        {
            if (_run is not null)
            {
                await RunAsync($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
                await _run.DisposeAsync();
            }
        }

        public static async Task RunAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 60 };
            await command.ExecuteNonQueryAsync();
        }
    }
}
