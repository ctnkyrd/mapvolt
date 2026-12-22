using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.RunningUnavailable;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>A layer that is off already does not stop a new document. Every other problem still does.</summary>
public sealed class RunningUnavailableTests
{
    private static readonly string Lakes = Layer("lakes", body: NeedsClass + Filled("#112233"));
    private static readonly string Woods = Layer("woods", "land");

    // A third source, so that the layer can move to one that no other layer needs.
    private static readonly string Before =
        Head.Replace("layers:\n", "  hill: { type: postgis, connection: env:HILL_DB }\nlayers:\n")
        + Layer("fields", "land")
        + Lakes
        + Woods;

    private static readonly Dictionary<string, string> _after = new()
    {
        ["nothing"] = Before,
        ["colour"] = Before.Replace("#112233", "#445566"),
        ["title"] = Before.Replace(Lakes, Lakes + "    title: Göller\n"),
        ["place"] = Before.Replace(Lakes + Woods, Woods + Lakes),
        ["filter"] = Before.Replace("class: x", "class: y"),
        ["name"] = Before.Replace("  lakes:", "  ponds:"),
        ["other source"] = Before.Replace("source: city", "source: hill"),
        ["source changed"] = Before.Replace("env:CITY_DB", "env:NEW_DB"),
    };

    public static IEnumerable<TheoryDataRow<string, string, string>> Cases() =>
        from before in new[] { "busy", "dropped", "works", "missing" }
        from change in before == "missing" ? ["nothing"] : _after.Keys.ToArray()
        from now in new[] { "fits", "other columns", "dropped", "down", "busy" }
        select new TheoryDataRow<string, string, string>(before, change, now);

    /// <summary>The five points of the package. Question 3: the reason is the one of now, not of before.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Only_a_layer_that_is_off_and_did_not_change_may_stay_off(string before, string change, string now)
    {
        var running = before switch
        {
            "works" => await Running(Before),
            "missing" => await Running(Before.Replace(Lakes, "")),
            _ => await RunningWith(Before, ("lakes", before)),
        };
        var text = _after[change];
        var name = change == "name" ? "ponds" : "lakes";
        var same = before != "missing" && change is "nothing" or "colour" or "title" or "place";
        var silent = now is "down" or "busy";
        var expected =
            now == "fits" ? "new facts"
            : !same || (before == "works" && !silent) ? "refused"
            : before == "works" ? "known facts, ask again"
            : (silent ? TableSilent : DoesNotFit) + ", ask again";
        // Without a running configuration nothing is forgiven, so these are the texts of today.
        var problems = silent || now == "fits" ? [] : (await World((name, now)).Compile(text, null)).Errors;
        var world = World((name, now));

        if (expected == "refused")
        {
            var refused = await world.Compile(text, running);

            Assert.Null(refused.Snapshot);
            Assert.Equal(
                silent ? [world.Refused(name)] : problems.Select(p => p.Message),
                refused.Errors.Select(e => e.Message)
            );
            return;
        }

        var result = await world.Accepted(text, running);

        Assert.Equal(["new facts", expected, "new facts"], [result.Of("fields"), result.Of(name), result.Of("woods")]);
        Assert.Equal(silent, !result.SilentSources.IsEmpty);
        if (!silent)
        {
            Assert.Equal(problems, result.Warnings); // line, path and text, as a warning now
        }
    }

    /// <summary>Question 1: a condition of a style asks for a column, and nobody can check it.</summary>
    [Theory]
    [InlineData("busy", "down")]
    [InlineData("busy", "other columns")]
    [InlineData("dropped", "dropped")]
    public async Task A_new_condition_on_a_layer_that_is_off_is_a_change(string before, string now)
    {
        var running = await RunningWith(Before, ("lakes", before));
        var text = Before.Replace("\"#112233\"\n", "\"#112233\"\n            when: { clas: lake }\n");

        var result = await World(("lakes", now)).Compile(text, running);

        Assert.Null(result.Snapshot);
        Assert.Contains(result.Errors, e => e.Path.StartsWith("layers.lakes", StringComparison.Ordinal));
    }

    // ---- what the operator reads, and whom to ask again ----

    /// <summary>Question 2: one warning at the source that counts, and one at each layer, because the first names none.</summary>
    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task A_silent_source_is_named_and_so_is_each_layer_that_stays_off(ErrorKind kind)
    {
        const string down = "Source city, layer roads: the database does not answer. Try again later.";
        const string counts = "1 layer keeps what is known about its table. 2 layers are unavailable.";
        var text = Head + Layer("roads") + Layer("lakes") + Layer("fields", "land") + Layer("ponds");
        var running = await RunningWith(text, ("lakes", "busy"), ("ponds", "dropped"));
        var world = Without(kind, "city");
        var isBusy = kind == ErrorKind.Busy;
        world.Message = l => isBusy ? down.Replace("roads", l.Name, StringComparison.Ordinal) : down;
        var others = isBusy ? " 2 more layers have the same error: lakes and ponds." : "";

        var result = await world.Accepted("# one more line\n" + text, running);

        Assert.Equal(new(4, 3, "sources.city", $"sources.city: {counts} {down}{others}"), result.Warnings[0]);
        Assert.Equal(
            [(10, 3, "layers.lakes"), (16, 3, "layers.ponds")],
            result.Warnings.Skip(1).Select(w => (w.Line, w.Column, w.Path))
        );
        Assert.Equal(["city"], result.SilentSources);
        Assert.Equal(["roads", "lakes", "ponds"], result.Unchecked);
    }

    [Fact]
    public async Task Many_layers_that_stay_off_hide_neither_their_source_nor_a_real_mistake()
    {
        string[] names = [.. Enumerable.Range(0, 120).Select(i => $"l{i:000}")];
        var text = Head + string.Concat(names.Select(n => Layer(n)));
        var running = await RunningWith(text, [.. names.Select(n => (n, "dropped"))]);
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var accepted = await world.Accepted(text, running);
        var refused = await Without(ErrorKind.SourceUnavailable, "city")
            .Compile(text + Layer("fields", "land", "    key: nope\n"), running);

        Assert.InRange(world.Asked.Length, 1, 8); // as many as run side by side
        Assert.All(accepted.Snapshot!.Unavailable, l => Assert.Equal(TableSilent, l.Reason)); // also of those not asked
        Assert.Equal("layers.fields.key", Assert.Single(refused.Errors).Path);
        Assert.All([accepted, refused], r => Assert.Single(r.Warnings, w => w.Path == "sources.city"));
    }

    /// <summary>Question 5: a refused document has no layers to ask again. What runs keeps its own list.</summary>
    [Fact]
    public async Task Unchecked_are_the_layers_that_are_off_and_those_that_keep_their_facts()
    {
        var text = Head + string.Concat("fbdace".Select(c => Layer($"{c}")));
        var running = await RunningWith(text, ("a", "busy"), ("b", "dropped"), ("c", "dropped"));
        (string, string)[] now = [("a", "busy"), ("b", "dropped"), ("d", "busy")];

        var result = await World(now).Accepted(text, running);
        var refused = await World(now).Compile(text + Layer("g", body: "    key: nope\n"), running);
        var first = await World().Accepted(text, null);

        Assert.Equal(["b", "d", "a"], result.Unchecked); // c fits again
        Assert.Equal("layers.g.key", Assert.Single(refused.Errors).Path);
        Assert.All([refused, first], r => Assert.Equal<string>([], r.Unchecked));
    }

    // ---- what a layer that stays off still shows ----

    [Theory]
    [InlineData("busy")]
    [InlineData("dropped")]
    public async Task It_shows_the_names_colours_and_scale_ranges_of_its_new_styles(string now)
    {
        static string Text(string style, int to, string colour) =>
            $"{Head}{Layer("lakes")}    styles:\n      {style}:\n        rules:\n"
            + $"          - {{ when: {{ gone: x }}, scale: {{ from: 500, to: {to} }}, fill: \"{colour}\" }}\n";
        var running = await RunningWith(Text("day", 10000, "#112233"), ("lakes", "busy"));

        var result = await World(("lakes", now)).Accepted(Text("night", 20000, "#445566"), running);

        var style = Assert.Single(Assert.Single(result.Snapshot!.Unavailable).Styles);
        Assert.Equal("night", style.Name);
        Assert.Equal([new CompiledRule(-1, 500, 20000, new Rgba(0x44, 0x55, 0x66, 255), null, null)], style.Rules);
    }

    /// <summary>Question 4: the extent that runs, then that of the table that does not fit.</summary>
    [Theory]
    [InlineData(10, "down", 10)]
    [InlineData(10, "dropped", 10)]
    [InlineData(10, "20", 10)]
    [InlineData(null, "20", 20)]
    [InlineData(null, "down", null)]
    public async Task It_keeps_its_extent(int? known, string now, int? expected)
    {
        static Box? At(int? west) => west is { } x ? new Box(x, 50, x + 1, 51) : null;
        static LayerFacts Wrong(int? west) => OtherColumns with { Crs = FakeProjection.Wgs84, Extent = At(west) };
        var text = Head + Layer("lakes", body: NeedsClass);
        var start = await new SilentSourceWorld { Answer = _ => Wrong(known) }.CompileActive(text, known: null);
        var world = World(("lakes", now));
        world.Answer = now == "20" ? _ => Wrong(20) : world.Answer;

        var result = await world.Accepted(text, new RunningConfiguration(Parse(text), start.Snapshot));

        Assert.Equal(At(expected), Assert.Single(result.Snapshot!.Unavailable).Extent?.Geographic);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("dropped")]
    public async Task Layers_that_stay_off_change_neither_the_order_nor_a_default_colour(string now)
    {
        // More layers than colours, and one that takes none. The new document has another first and another last layer.
        string[] names = [.. Enumerable.Range(0, 30).Select(i => $"l{i}")];
        var layers = string.Concat(names.Select(n => Layer(n, body: n == "l4" ? Filled("#010203") : "")));
        (string, string)[] Off(string state) => [.. names.Where((_, i) => i % 3 == 1).Select(n => (n, state))];
        var running = await RunningWith(Head + layers, Off("busy"));
        var text = Head + Layer("first", "land") + layers + Layer("last", "land");
        var normal = (await World().Compile(text, null)).Snapshot!.Layers;

        var snapshot = (await World(Off(now)).Accepted(text, running)).Snapshot!; // checks the order and each Index

        Assert.Equal(10, snapshot.Unavailable.Length);
        Assert.All(snapshot.InOrder, l => Assert.Equal(Dump(normal[l.Definition.Name].Styles), Dump(l.Styles)));
        Assert.All(snapshot.Unavailable, l => Assert.Equal(Dump(normal[l.Definition.Name].Styles), Dump(l.Styles)));
    }

    // ---- from the outage to the normal state ----

    /// <summary>Question 6: "roads" runs on known facts, so it counts as a layer that works.</summary>
    [Fact]
    public async Task A_start_during_an_outage_then_repairs_then_the_database_comes_back()
    {
        static string Text(string colour) =>
            Head + Layer("lakes") + Layer("fields", "land", Filled(colour)) + Layer("ponds") + Layer("roads");
        static SilentSourceWorld Outage() => Without(ErrorKind.SourceUnavailable, "city");
        var start = await Outage().CompileActive(Text("#000001"), Known("roads"));
        var running = new RunningConfiguration(Parse(Text("#000001")), start.Snapshot);
        async Task<CompileResult> Apply(SilentSourceWorld world, string text)
        {
            var result = await world.Accepted(text, running);
            running = new RunningConfiguration(Parse(text), result.Snapshot!);
            return result;
        }

        // The outage goes on: two repairs, one after the other. A layer that is off can also be removed.
        await Apply(Outage(), Text("#000002"));
        var repaired = await Apply(Outage(), Text("#000003"));
        Assert.Equal(["lakes", "ponds", "roads"], repaired.Unchecked);
        Assert.Equal("known facts, ask again", repaired.Of("roads"));
        var removed = await Outage().Accepted(Text("#000003").Replace(Layer("ponds"), ""), running);
        Assert.Equal(["lakes", "roads"], removed.Unchecked);

        // The database is back without one table. That stops a layer that works, and none that is off.
        var refused = await World(("roads", "dropped")).Compile(Text("#000004"), running);
        Assert.Equal("layers.roads: Table t.roads does not exist.", Assert.Single(refused.Errors).Message);
        var back = await Apply(World(("ponds", "dropped")), Text("#000004"));
        Assert.Equal(["ponds"], back.Unchecked);
        Assert.Equal("layers.ponds: Table t.ponds does not exist.", Assert.Single(back.Warnings).Message);

        // Then the table too: nothing is left of the outage, and losing the table is a reason to refuse again.
        var normal = await Apply(World(), Text("#000005"));
        Assert.Equal(Dump((await World().Compile(Text("#000005"), null)).Snapshot), Dump(normal.Snapshot));
        Assert.Empty(normal.Unchecked);
        Assert.Empty(normal.Warnings);
        Assert.False((await World(("ponds", "dropped")).Compile(Text("#000005"), running)).IsValid);
    }
}
