using Mapvolt.Core;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>A server that runs takes a new document while a source is silent. Rules 1, 2, 3, 7, 8 and 9 of the package.</summary>
public sealed class SilentSourceTests
{
    private static string Lines(CompileResult result) => string.Join("\n", result.Errors.Concat(result.Warnings));

    private static void Accepted(CompileResult result) => Assert.True(result.IsValid, Lines(result));

    // ---- without a running configuration ----

    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task Without_a_running_configuration_a_silent_source_is_still_an_exception(ErrorKind kind)
    {
        var text = Head + Layer("lakes") + Layer("fields", "land");

        var thrown = await Assert.ThrowsAsync<MapvoltException>(() => Without(kind, "city").Compile(text, null));

        Assert.Equal(kind, thrown.Kind);
    }

    [Fact]
    public async Task When_all_sources_answer_none_is_silent()
    {
        var text = Head + Layer("lakes") + Layer("fields", "land");
        var running = await Running(text);

        var first = await new SilentSourceWorld().Compile(text, null);
        var next = await new SilentSourceWorld().Compile(text, running);
        var wrong = await new SilentSourceWorld().Compile(Head + Layer("lakes", body: "    key: nope\n"), running);

        Accepted(first);
        Accepted(next);
        Assert.False(wrong.IsValid);
        Assert.All([first, next, wrong], r => Assert.Empty(r.SilentSources));
        Assert.All([first, next, wrong], r => Assert.Empty(r.Warnings));
    }

    // ---- what silent means ----

    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task A_new_colour_is_accepted_while_the_source_is_silent(ErrorKind kind)
    {
        var running = await Running(Head + Layer("lakes", body: Filled("#112233")));

        var result = await Without(kind, "city").Compile(Head + Layer("lakes", body: Filled("#445566")), running);

        Accepted(result);
        Assert.Equal(["city"], result.SilentSources);
        var layer = result.Snapshot!.Layers["lakes"];
        Assert.Equal(new Rgba(0x44, 0x55, 0x66, 255), layer.Styles[0].Rules[0].Fill);
        Assert.Equal(RowsBefore, layer.Facts.EstimatedRows);
    }

    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task Also_a_document_that_is_refused_gives_a_result_and_no_exception(ErrorKind kind)
    {
        var running = await Running(Head + Layer("lakes"));
        var world = Without(kind, "city");

        var result = await world.Compile(Head + Layer("lakes") + Layer("rivers"), running);

        Assert.False(result.IsValid);
        Assert.Equal(["city"], result.SilentSources);
        Assert.Equal(world.Refused("rivers"), Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task An_error_that_is_an_answer_is_not_silence_and_the_old_facts_are_not_used()
    {
        var text = Head + Layer("lakes");
        var running = await Running(text);
        var world = new SilentSourceWorld
        {
            Answer = _ => throw new MapvoltException(ErrorKind.InvalidParameter, "Table t.lakes does not exist."),
        };

        var result = await world.Compile(text, running);

        Assert.Equal("layers.lakes: Table t.lakes does not exist.", Assert.Single(result.Errors).Message);
        Assert.Empty(result.SilentSources);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Silent_sources_come_once_each_in_the_order_of_the_document()
    {
        // Neither the order of the alphabet nor that of the layers.
        const string head =
            "version: 1\nsources:\n  zeta: { type: postgis, connection: env:Z }\n  alpha: { type: postgis, connection: env:A }\n  mid: { type: postgis, connection: env:M }\nlayers:\n";
        var text = head + Layer("a", "mid") + Layer("b", "alpha") + Layer("c", "zeta") + Layer("d", "mid");
        var running = await Running(text);

        var accepted = await Without(ErrorKind.SourceUnavailable, "mid", "zeta").Compile(text, running);
        var refused = await Without(ErrorKind.SourceUnavailable, "mid", "zeta")
            .Compile(text + Layer("e", "mid"), running);

        Accepted(accepted);
        Assert.False(refused.IsValid);
        Assert.Equal(["zeta", "mid"], accepted.SilentSources);
        Assert.Equal(["zeta", "mid"], refused.SilentSources);
    }

    // ---- which layers keep their facts ----

    [Fact]
    public async Task A_new_layer_on_a_silent_source_is_an_error_at_the_layer_word_for_word()
    {
        var running = await Running(Head + Layer("fields", "land"));
        var text = Head + Layer("fields", "land") + Layer("lakes");

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running);

        Assert.Null(result.Snapshot);
        Assert.Equal(
            new ConfigurationError(
                9,
                3,
                "layers.lakes",
                "layers.lakes: this layer is new or changed, and its table cannot be checked now. Source city, layer lakes: the database does not answer. Try again later."
            ),
            Assert.Single(result.Errors)
        );
    }

    [Fact]
    public async Task Two_sources_one_silent_and_a_new_layer_on_the_one_that_answers_is_accepted()
    {
        var running = await Running(Head + Layer("lakes") + Layer("fields", "land"));
        var text = Head + Layer("lakes") + Layer("fields", "land") + Layer("woods", "land");

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running);

        Accepted(result);
        Assert.Equal(["lakes", "fields", "woods"], result.Snapshot!.InOrder.Select(l => l.Definition.Name));
        Assert.Equal([RowsBefore, RowsNow, RowsNow], result.Snapshot.InOrder.Select(l => l.Facts.EstimatedRows));
        Assert.Equal(["city"], result.SilentSources);
    }

    [Fact]
    public async Task A_layer_can_move_away_from_a_silent_source_but_not_to_it()
    {
        var onCity = await Running(Head + Layer("lakes"));
        var onLand = await Running(Head + Layer("lakes", "land"));

        var away = await Without(ErrorKind.SourceUnavailable, "city").Compile(Head + Layer("lakes", "land"), onCity);
        var world = Without(ErrorKind.SourceUnavailable, "city");
        var there = await world.Compile(Head + Layer("lakes"), onLand);

        Accepted(away);
        Assert.Equal(RowsNow, away.Snapshot!.Layers["lakes"].Facts.EstimatedRows);
        Assert.Empty(away.SilentSources); // nobody needed it
        Assert.Equal(world.Refused("lakes"), Assert.Single(there.Errors).Message);
    }

    [Theory]
    [InlineData("Lakes")]
    [InlineData("lakes2")]
    public async Task A_layer_with_another_name_is_new(string name)
    {
        // The same table and the same title: only the name is another one.
        static string Text(string name) =>
            $"{Head}  {name}:\n    source: city\n    table: t.lakes\n    title: Göller\n";
        var running = await Running(Text("lakes"));
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(Text(name), running);

        Assert.Equal(world.Refused(name), Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task Every_new_or_changed_layer_is_named_together_with_the_errors_of_other_layers()
    {
        var running = await Running(Head + Layer("a") + Layer("b") + Layer("c", "land"));
        var text =
            Head
            + Layer("a", body: "    geometry: shape\n")
            + Layer("b")
            + Layer("c", "land", "    key: nope\n")
            + Layer("d");
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.Equal(["layers.a", "layers.c.key", "layers.d"], result.Errors.Select(e => e.Path));
        Assert.Equal(world.Refused("a"), result.Errors[0].Message);
        Assert.Equal(world.Refused("d"), result.Errors[2].Message);
    }

    // ---- one warning per silent source ----

    [Theory]
    [InlineData(
        12,
        "sources.city: 12 layers keep what is known about their tables. Source city, layer roads: the database does not answer. Try again later."
    )]
    [InlineData(
        2,
        "sources.city: 2 layers keep what is known about their tables. Source city, layer roads: the database does not answer. Try again later."
    )]
    [InlineData(
        1,
        "sources.city: 1 layer keeps what is known about its table. Source city, layer roads: the database does not answer. Try again later."
    )]
    public async Task One_warning_at_the_source_counts_the_layers_that_keep_their_facts(int layers, string message)
    {
        var text =
            Head + Layer("fields", "land") + string.Concat(Enumerable.Range(0, layers).Select(i => Layer($"l{i}")));
        var running = await Running(text);
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Message = _ => "Source city, layer roads: the database does not answer. Try again later.";

        var result = await world.Compile(text, running);

        Accepted(result);
        Assert.Equal(new ConfigurationError(3, 3, "sources.city", message), Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task Two_silent_sources_give_two_warnings_each_at_its_own_place()
    {
        var text = Head + Layer("a", "land") + Layer("b") + Layer("c") + Layer("d");
        var running = await Running(text);

        var result = await Without(ErrorKind.Busy, "city", "land").Compile(text, running);

        Accepted(result);
        Assert.Equal(
            [
                new ConfigurationError(
                    3,
                    3,
                    "sources.city",
                    "sources.city: 3 layers keep what is known about their tables. Source city, layer b: the database does not answer. Try again later. 2 more layers have the same error: c and d."
                ),
                new ConfigurationError(
                    4,
                    3,
                    "sources.land",
                    "sources.land: 1 layer keeps what is known about its table. Source land, layer a: the database does not answer. Try again later."
                ),
            ],
            result.Warnings
        );
    }

    [Fact]
    public async Task The_warning_is_at_the_source_of_the_new_document()
    {
        var running = await Running(Head + Layer("lakes"));
        const string moved = "# one more line\n# and another\n" + Head;

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(moved + Layer("lakes"), running);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal((5, 3), (warning.Line, warning.Column));
    }

    [Fact]
    public async Task No_layer_kept_its_facts_then_no_warning_but_the_source_is_silent()
    {
        var running = await Running(Head + Layer("fields", "land"));
        var text = Head + Layer("fields", "land") + Layer("lakes");

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running);

        Assert.Equal(["city"], result.SilentSources);
        Assert.Empty(result.Warnings);
        Assert.Single(result.Errors);
    }

    [Fact]
    public async Task The_warning_comes_with_errors_too_and_does_not_count_the_refused_layers()
    {
        var running = await Running(Head + Layer("a") + Layer("b"));
        var text = Head + Layer("a") + Layer("b") + Layer("c") + Layer("d") + Layer("e");
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.Equal(3, result.Errors.Length);
        Assert.Equal(world.Kept("city", 2), Assert.Single(result.Warnings).Message);
    }

    [Fact]
    public async Task A_layer_that_kept_its_facts_and_fails_the_check_of_its_columns_counts_in_the_warning()
    {
        var running = await Running(Head + Layer("a") + Layer("b"));
        var text = Head + Layer("a", body: Filled("#112233", "{ nope: 1 }")) + Layer("b");
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.Equal("layers.a.styles.default.rules[0].when.nope", Assert.Single(result.Errors).Path);
        Assert.Equal(world.Kept("city", 2), Assert.Single(result.Warnings).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_warning_about_a_source_is_there_also_with_more_than_100_warnings_about_layers(
        bool sourcesComeFirst
    )
    {
        // 33 conditions are one too many for an overview: a warning for each of the 120 layers.
        var rules = string.Concat(
            Enumerable.Range(0, 33).Select(i => $"          - {{ when: {{ class: v{i} }}, fill: \"#ffffff\" }}\n")
        );
        var body = "    styles:\n      default:\n        rules:\n" + rules;
        var layers = "layers:\n" + string.Concat(Enumerable.Range(0, 120).Select(i => Layer($"l{i}", body: body)));
        const string sources = "sources:\n  city: { type: postgis, connection: env:CITY_DB }\n";
        var text = "version: 1\n" + (sourcesComeFirst ? sources + layers : layers + sources);
        var running = await Running(text);
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Accepted(result);
        Assert.Contains(result.Warnings, w => w.Message.StartsWith("More than 100 ", StringComparison.Ordinal));
        var warning = Assert.Single(result.Warnings, w => w.Path == "sources.city");
        Assert.Equal(world.Kept("city", 120), warning.Message);
        Assert.Equal(LineOf(text, "  city:"), warning.Line);
        if (sourcesComeFirst)
        {
            Assert.Equal(warning, result.Warnings[0]);
        }
    }

    // ---- whose message is shown ----

    [Fact]
    public async Task The_message_of_the_source_survives_word_for_word()
    {
        // Only the source knows what to do about its silence, so its text must come through.
        const string grant =
            "Source city, layer lakes: the database does not let this server read the table. Ask the operator to grant "
            + "SELECT on it, USAGE on its schema and USAGE on the schema that holds PostGIS.";
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Message = _ => grant;
        var known = await Running(Head + Layer("lakes"));
        var unknown = await Running(Head);

        var kept = await world.Compile(Head + Layer("lakes"), known);
        var refused = await world.Compile(Head + Layer("lakes"), unknown);

        Assert.Equal(
            "sources.city: 1 layer keeps what is known about its table. " + grant,
            Assert.Single(kept.Warnings).Message
        );
        Assert.Equal(
            "layers.lakes: this layer is new or changed, and its table cannot be checked now. " + grant,
            Assert.Single(refused.Errors).Message
        );
    }

    [Fact]
    public async Task A_layer_that_was_asked_shows_its_own_message_and_the_warning_that_of_the_first_in_the_document()
    {
        // Busy: every layer is asked. The first one fails last.
        var running = await Running(Head + Layer("a") + Layer("b"));
        var text = Head + Layer("a") + Layer("b") + Layer("c") + Layer("d");
        var world = Without(ErrorKind.Busy, "city");
        world.Delay = layer => TimeSpan.FromMilliseconds(layer.Name == "a" ? 100 : 0);
        world.Message = layer => $"Message of {layer.Name}.";

        var result = await world.Compile(text, running);

        Assert.Equal(
            [
                "layers.c: this layer is new or changed, and its table cannot be checked now. Message of c.",
                "layers.d: this layer is new or changed, and its table cannot be checked now. Message of d.",
            ],
            result.Errors.Select(e => e.Message)
        );
        Assert.Equal(
            "sources.city: 2 layers keep what is known about their tables. Message of a.",
            Assert.Single(result.Warnings).Message
        );
    }

    // ---- document and snapshot belong together ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_snapshot_of_another_document_is_refused_whether_the_source_answers_or_not(bool answers)
    {
        var text = Head + Layer("lakes", body: Filled("#112233"));
        var running = await Running(text);
        var other = await Running(Head + Layer("lakes", body: Filled("#445566")));
        var world = answers ? new SilentSourceWorld() : Without(ErrorKind.SourceUnavailable, "city");

        Accepted(await world.Compile(text, running));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            world.Compile(text, new RunningConfiguration(running.Document, other.Snapshot))
        );
    }

    [Fact]
    public async Task The_number_of_the_revision_says_nothing_about_the_document()
    {
        // The host compiles first and gives the number afterwards.
        var text = Head + Layer("lakes");
        var running = await Running(text);
        running = running with { Snapshot = running.Snapshot with { Revision = 41 } };

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running, revision: 42);

        Accepted(result);
        Assert.Equal(42, result.Snapshot!.Revision);
    }

    // ---- cancelling and unexpected errors ----

    [Fact]
    public async Task A_cancelled_token_stops_the_compile_before_anybody_is_asked()
    {
        var text = Head + Layer("lakes");
        var running = await Running(text);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var world = Without(ErrorKind.SourceUnavailable, "city");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Compile(text, running, ct: cts.Token));

        Assert.Empty(world.Asked);
    }

    [Theory]
    [InlineData(ErrorKind.SourceUnavailable)]
    [InlineData(ErrorKind.Busy)]
    public async Task A_cancel_that_the_source_reports_as_silence_is_still_a_cancel(ErrorKind kind)
    {
        // A driver can turn the cancel into an error of the connection. It must not become a snapshot with old facts.
        var text = Head + Layer("lakes");
        var running = await Running(text);
        using var cts = new CancellationTokenSource();
        var world = new SilentSourceWorld
        {
            Silence = _ =>
            {
                cts.Cancel();
                return kind;
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Compile(text, running, ct: cts.Token));
    }

    [Fact]
    public async Task An_unexpected_exception_comes_through_although_the_layer_is_unchanged_and_another_source_is_silent()
    {
        var text = Head + Layer("lakes") + Layer("fields", "land");
        var running = await Running(text);
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Answer = _ => throw new InvalidOperationException("a bug");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => world.Compile(text, running));

        Assert.Equal("a bug", thrown.Message);
    }
}
