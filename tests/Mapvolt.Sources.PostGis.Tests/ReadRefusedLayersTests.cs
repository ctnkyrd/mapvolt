using Mapvolt.Core;
using Mapvolt.Testing;
using Npgsql;
using static Mapvolt.Sources.PostGis.Tests.ReadRefusedTests;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A read of several layers is one batch of statements, and PostgreSQL stops at the first one it refuses. The layer of
/// that statement is named, never another layer of the read. Refused reads give back what they hold.
/// </summary>
public sealed class ReadRefusedLayersTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TestDatabase.Variable)))
        {
            await ReaderDatabase.RunAsync($"DROP TABLE IF EXISTS {TableA}, {TableB}; DROP TYPE IF EXISTS {KindType};");
        }
    }

    private const string TableA = "reader_tests.refused_a";
    private const string TableB = "reader_tests.refused_b";

    /// <summary>
    /// Layers a and b, each on its own table with a style condition on kind, and x on the table of a with a rule that is
    /// out of scale at 1:1000. The facts are taken before any change.
    /// </summary>
    private static async Task<(IVectorSource Source, Func<string, LayerQuery> Query)> TwoTablesAsync(
        PostGisSources sources
    )
    {
        await CreateAsync(TableA);
        await ReaderDatabase.RunAsync(
            $"DROP TABLE IF EXISTS {TableB}; CREATE TABLE {TableB} (LIKE {TableA} INCLUDING ALL);"
        );
        await ReaderDatabase.RunAsync($"INSERT INTO {TableB} SELECT * FROM {TableA}; ANALYZE {TableB};");
        var source = sources.Get("city");
        var a = Styled(KindIsA, "a", TableA);
        var b = Styled(KindIsA, "b", TableB);
        var x = Styled(KindIsA, "x", TableA);
        var facts = new Dictionary<string, LayerFacts>
        {
            ["a"] = await source.InspectAsync(a, Ct),
            ["b"] = await source.InspectAsync(b, Ct),
            ["x"] = await source.InspectAsync(x, Ct),
        };
        var queries = new Dictionary<string, LayerQuery>
        {
            ["a"] = Map(a, facts["a"], KindIsA),
            ["b"] = Map(b, facts["b"], KindIsA),
            ["x"] = Layers.Query(
                x,
                facts["x"],
                Layers.Everything,
                conditions: [KindIsA],
                style: Layers.Style(Layers.Rule(0, from: 0, to: 500))
            ),
        };
        return (source, name => queries[name]);
    }

    private static void AssertStale(MapvoltException error, string layer, string sqlState)
    {
        Assert.Equal(ErrorKind.SourceUnavailable, error.Kind);
        Assert.Equal(Changed(layer), error.Message);
        Assert.Equal(sqlState, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(layer, error.StaleLayer);
    }

    [Fact]
    public async Task In_a_read_of_several_layers_the_layer_whose_statement_was_refused_is_named()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query) = await TwoTablesAsync(sources);
        await ReaderDatabase.RunAsync($"ALTER TABLE {TableB} DROP COLUMN kind");

        var (first, firstError) = await RefusedAsync(source, query("a"), query("b"));
        Assert.Contains(0, first);
        Assert.DoesNotContain(1, first);
        AssertStale(firstError, "b", "42703");

        var (second, secondError) = await RefusedAsync(source, query("b"), query("a"));
        Assert.Empty(second);
        AssertStale(secondError, "b", "42703");
    }

    /// <summary>The first layer has no statement at this scale, so the refused statement is the first one sent.</summary>
    [Fact]
    public async Task A_layer_out_of_scale_before_the_refused_one_is_not_named()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query) = await TwoTablesAsync(sources);
        await ReaderDatabase.RunAsync($"ALTER TABLE {TableB} DROP COLUMN kind");

        var (chunks, error) = await RefusedAsync(source, query("x"), query("b"));

        Assert.DoesNotContain(1, chunks);
        AssertStale(error, "b", "42703");
    }

    /// <summary>PostgreSQL stops at the first refused statement. The next one is found by the next read.</summary>
    [Fact]
    public async Task When_two_layers_changed_the_first_is_named_and_the_second_after_the_first_was_inspected()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query) = await TwoTablesAsync(sources);
        await ToEnumAsync(TableA);
        await ReaderDatabase.RunAsync($"ALTER TABLE {TableB} DROP COLUMN kind");

        var (_, first) = await RefusedAsync(source, query("a"), query("b"));
        AssertStale(first, "a", "42883");

        await source.InspectAsync(Styled(KindIsA, "a", TableA), Ct);
        var (chunks, second) = await RefusedAsync(source, query("a"), query("b"));
        Assert.Contains(0, chunks);
        AssertStale(second, "b", "42703");
    }

    /// <summary>The inspection finds the table of b as it was, so the next refusal is held. It names b, not a.</summary>
    [Fact]
    public async Task A_held_refusal_names_the_layer_of_the_refused_statement()
    {
        await using var sources = ReaderDatabase.Sources();
        var (source, query) = await TwoTablesAsync(sources);
        await ToEnumAsync(TableB);
        var (_, first) = await RefusedAsync(source, query("a"), query("b"));
        AssertStale(first, "b", "42883");
        await ReaderDatabase.RunAsync($"ALTER TABLE {TableB} ALTER COLUMN kind TYPE text USING kind::text");
        await source.InspectAsync(Styled(KindIsA, "b", TableB), Ct);
        await ToEnumAsync(TableB);

        var (_, held) = await RefusedAsync(source, query("a"), query("b"));

        Assert.Equal((ErrorKind.SourceUnavailable, Missing("b")), (held.Kind, held.Message));
        Assert.Equal("42883", Assert.IsType<PostgresException>(held.InnerException).SqlState);
        Assert.Null(held.StaleLayer);
    }

    // ---- ownership ----

    /// <summary>
    /// Many refused reads in a row, half of them after chunks of a layer that fits were handed out, give every connection
    /// and every block back. A read that fits then gets a connection at once: with a connection lost, it would wait for
    /// the deadline and end busy.
    /// </summary>
    [Fact]
    public async Task Refused_reads_give_back_their_connections_and_blocks()
    {
        var limits = new PostGisLimits { MaxConnections = 2, Deadline = TimeSpan.FromSeconds(3) };
        await using var sources = ReaderDatabase.Sources(limits: limits);
        var (source, query) = await TwoTablesAsync(sources);
        await ReaderDatabase.RunAsync($"ALTER TABLE {TableB} DROP COLUMN kind");
        var lease = new AuditedLease();
        var errors = new List<MapvoltException>();

        for (var read = 0; read < 3 * limits.MaxConnections; read++)
        {
            LayerQuery[] queries = read % 2 == 0 ? [query("b")] : [query("a"), query("b")];
            var chunks = 0;
            errors.Add(
                await Assert.ThrowsAsync<MapvoltException>(async () =>
                {
                    await foreach (var chunk in source.ReadAsync(queries, lease, Ct))
                    {
                        using (chunk)
                        {
                            source.Decode(chunk, lease).Batch.Dispose();
                            chunks++;
                        }
                    }
                })
            );
            Assert.Equal(read % 2 == 1, chunks > 0);
        }

        var answer = await Layers.ReadAsync(source, [query("a")], ct: Ct);
        Assert.Equal([1L], answer.Ids());
        lease.Dispose();
        Assert.Equal(0, lease.Blocks);
        Assert.Empty(lease.Mistakes);
        Assert.All(errors, error => AssertStale(error, "b", "42703"));
    }

    /// <summary>
    /// The statement before the refused one gave no row, gave several chunks, or a layer without a statement stands
    /// between them. Each time the refused statement is the one being opened.
    /// </summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("many")]
    [InlineData("null-between")]
    public async Task The_refused_second_statement_is_named(string first)
    {
        await CreateAsync(TableB);
        await ReaderDatabase.RunAsync(
            $"""
            DROP TABLE IF EXISTS {TableA};
            CREATE TABLE {TableA} (id int PRIMARY KEY, geom geometry(Point, 4326), kind text, note text);
            INSERT INTO {TableA}
              SELECT i, ST_SetSRID(ST_MakePoint(29 + i * 1e-5, 41), 4326), 'a', 'n' FROM generate_series(1, 5000) i;
            ANALYZE {TableA};
            """
        );
        await using var sources = ReaderDatabase.Sources();
        var source = sources.Get("city");
        var a = Styled(KindIsA, "a", TableA);
        var b = Styled(KindIsA, "b", TableB);
        var x = Styled(KindIsA, "x", TableA);
        var factsA = await source.InspectAsync(a, Ct);
        var factsB = await source.InspectAsync(b, Ct);
        var factsX = await source.InspectAsync(x, Ct);
        var queryA =
            first == "empty"
                ? Layers.Query(
                    a,
                    factsA,
                    new Box(0, 0, 1, 1),
                    conditions: [KindIsA],
                    style: Layers.Style(Layers.Rule(0))
                )
                : Map(a, factsA, KindIsA);
        var outOfScale = Layers.Style(Layers.Rule(0, from: 0, to: 500));
        var queryX = Layers.Query(x, factsX, Layers.Everything, conditions: [KindIsA], style: outOfScale);
        await ReaderDatabase.RunAsync($"ALTER TABLE {TableB} DROP COLUMN kind");

        LayerQuery[] queries =
            first == "null-between" ? [queryA, queryX, Map(b, factsB, KindIsA)] : [queryA, Map(b, factsB, KindIsA)];
        var (chunks, error) = await RefusedAsync(source, queries);

        if (first == "many")
        {
            Assert.True(chunks.Count(c => c == 0) > 1, $"chunks of a: {chunks.Count(c => c == 0)}");
        }
        AssertStale(error, "b", "42703");
    }
}
