using System.Collections.Immutable;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// What a request may learn. A table that changed is never a mistake of the request, and no answer depends on a row that
/// the filter of the layer hides.
/// </summary>
public sealed class RequestChangedTableTests
{
    private static readonly Box _box = new(0, 0, 10, 10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Columns => DroppedColumnTests.Columns;

    /// <summary>The first source knows the table from the inspection, the second one has to look for it.</summary>
    [Fact]
    public async Task A_dropped_table_is_not_a_mistake_of_the_request()
    {
        await using var known = await Asked.StartAsync(await DroppedColumnTests.CreateAsync("state", false, false));
        await using var fresh = known.WithNewSource();
        await ReaderDatabase.RunAsync("DROP TABLE reader_tests.dropped");

        foreach (var asked in new[] { known, fresh })
        {
            await asked.SaysThatTheTableHasChangedAsync();
            await asked.SaysThatTheTableHasChangedAsync(new IsNull("secret"));
            await asked.SaysThatTheTableHasChangedAsync(box: _box);
            await asked.FailsAsync(ErrorKind.SourceUnavailable, asked.Map(_box));
        }
    }

    /// <summary>The names mean something else to PostgreSQL when the column is gone, see <see cref="DroppedColumnTests"/>.</summary>
    [Theory]
    [MemberData(nameof(Columns))]
    public async Task A_dropped_column_is_no_answer_in_any_condition(string column)
    {
        await using var known = await Asked.StartAsync(await DroppedColumnTests.CreateAsync(column, false, false));
        await using var fresh = known.WithNewSource();
        RowFilter[] filters =
        [
            new Like(column, "%", true),
            new Like(column, "%", false),
            new Not(new Like(column, "x", true)),
            new Not(new IsNull(column)),
            new Or([new IsNull(column), new Not(new Compare(column, CompareOperator.Equal, "x"))]),
        ];
        foreach (var filter in filters)
        {
            Assert.Equal("1 2", await known.IdsAsync(filter));
        }

        Assert.Equal("", await known.IdsAsync(new IsNull(column)));
        await DroppedColumnTests.DropAsync(column);

        foreach (var filter in filters.Append(new IsNull(column)))
        {
            await known.SaysThatTheTableHasChangedAsync(filter);
            await fresh.SaysThatTheTableHasChangedAsync(filter);
        }
    }

    [Fact]
    public async Task A_dropped_geometry_is_no_answer_for_a_box()
    {
        await using var known = await Asked.StartAsync(await DroppedColumnTests.CreateAsync("state", false, false));
        await using var fresh = known.WithNewSource();
        Assert.Equal("1 2", await known.IdsAsync(new InBox(_box), _box));
        await DroppedColumnTests.DropAsync("geom");

        foreach (var asked in new[] { known, fresh })
        {
            await asked.SaysThatTheTableHasChangedAsync(box: _box);
            await asked.SaysThatTheTableHasChangedAsync(new InBox(_box));
            await asked.SaysThatTheTableHasChangedAsync(new Not(new InBox(_box)));
        }
    }

    /// <summary>The operator wrote them, so a client is told neither that its filter is wrong nor what they say.</summary>
    [Theory]
    [InlineData("DROP COLUMN state")]
    [InlineData("ALTER COLUMN state TYPE int USING 1")]
    public async Task A_condition_of_the_layer_that_does_not_fit_any_more_is_not_a_mistake_of_the_request(string change)
    {
        await using var known = await Asked.StartAsync(await DroppedColumnTests.CreateAsync("state", false, true));
        await using var fresh = known.WithNewSource();
        await using var styled = await Asked.StartAsync(await DroppedColumnTests.CreateAsync("state", false, false));
        await using var styledFresh = styled.WithNewSource();
        await ReaderDatabase.RunAsync($"ALTER TABLE reader_tests.dropped {change}");

        await fresh.SaysThatTheTableHasChangedAsync();
        await fresh.SaysThatTheTableHasChangedAsync(new IsNull("secret"));
        await fresh.FailsAsync(ErrorKind.SourceUnavailable, fresh.Map(_box));
        var rule = new Compare("state", CompareOperator.Equal, "open");
        await styledFresh.FailsAsync(ErrorKind.SourceUnavailable, styledFresh.Map(_box, [rule]));
    }

    /// <summary>
    /// PostgreSQL may test a condition of the request before the filter of the layer. So every question is asked twice:
    /// without the hidden row, and with one that would end a careless statement. Rows and errors stay the same.
    /// </summary>
    [Fact]
    public async Task No_request_learns_of_a_hidden_row()
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.hiding;
            CREATE TABLE reader_tests.hiding (id int PRIMARY KEY, level int, name text, cost numeric, geom geometry(Geometry, 3857));
            INSERT INTO reader_tests.hiding VALUES (1, 1, 'a', 1, 'SRID=3857;POINT(1 1)'), (2, 1, 'b', 2, 'SRID=3857;POINT(2 2)');
            """
        );
        // PostgreSQL begins with the cheap conditions. A list of eight is not one, and no index helps it.
        ImmutableArray<object> visible = [1L, 2L, 3L, 4L, 5L, 6L, 7L, 8L];
        await using var asked = await Asked.StartAsync(
            Layers.Layer("reader_tests.hiding", filter: new AnyOf("level", visible))
        );
        object[] numbers = [1L, 1.5, "2", 1e28, 1e29, 1e300, "1e300", "0.12345678901234567890123456789012345"];
        RowFilter[] questions =
        [
            .. numbers.Select(n => new Compare("cost", CompareOperator.Less, n)),
            .. numbers.Select(n => new AnyOf("cost", [1L, n])),
            .. new[] { "secret\\", "secret\\\\", "secret\\\\\\", "%", "s%" }.Select(p => new Like("name", p, true)),
            new InBox(_box),
            new InBox(new Box(double.NegativeInfinity, double.NegativeInfinity, double.PositiveInfinity, 10)),
            new IsNull("geom"),
        ];
        questions = [.. questions, .. questions.Select(q => new Not(q)), new Or(default)];

        var before = new List<string>();
        foreach (var question in questions)
        {
            before.Add(await AnswerAsync(asked, question));
        }

        await ReaderDatabase.RunAsync(
            """
            INSERT INTO reader_tests.hiding VALUES (3, 9, 'secret\x', 1e400, 'SRID=3857;POLYGON((0 0, 5 5, 5 0, 0 5, 0 0))'),
              (4, 9, 'secret', -1e400, ST_SetSRID(ST_MakePoint('NaN', 5), 3857)), (5, 9, NULL, NULL, NULL),
              (6, 9, 'secret', 0, ST_SetSRID(ST_MakeLine(ST_MakePoint('Infinity', 5), ST_MakePoint(0, 0)), 3857));
            """
        );
        for (var i = 0; i < questions.Length; i++)
        {
            Assert.Equal(before[i], await AnswerAsync(asked, questions[i]));
        }

        Assert.Contains("1 2", before);
        Assert.DoesNotContain(before, answer => answer.Contains("the database reported", StringComparison.Ordinal));
    }

    private static async Task<string> AnswerAsync(Asked asked, RowFilter filter)
    {
        try
        {
            return await asked.IdsAsync(filter);
        }
        catch (MapvoltException error)
        {
            return $"{error.Kind}: {error.Message}";
        }
    }

    /// <summary>
    /// A number of the document is compared as numeric too, at the largest value that apply lets through. So a row with
    /// 1e400, which no double can hold, ends neither a map nor a page. A larger number is refused at the inspection.
    /// </summary>
    [Fact]
    public async Task A_condition_of_the_layer_compares_numeric_as_numeric()
    {
        var layer = await DroppedColumnTests.CreateAsync("state", false, false);
        await ReaderDatabase.RunAsync("ALTER TABLE reader_tests.dropped ADD COLUMN cost numeric DEFAULT 5");
        foreach (var limit in new object[] { 7.9e28, -7.9e28, 1e-28 })
        {
            await using var asked = await Asked.StartAsync(
                layer with
                {
                    Filter = new Compare("cost", CompareOperator.NotEqual, limit),
                }
            );
            await ReaderDatabase.RunAsync(
                "INSERT INTO reader_tests.dropped (id, state, cost, geom) VALUES (3, 'open', 1e400, 'SRID=3857;POINT(3 3)')"
            );

            Assert.Equal("1 2 3", await asked.IdsAsync());
            Assert.Equal("1 3", await asked.IdsAsync(new Compare("state", CompareOperator.Equal, "open")));
            Assert.Equal(3, (await Layers.ReadAsync(asked.Source, [asked.Map(_box)], ct: Ct)).Rows);
            await ReaderDatabase.RunAsync("DELETE FROM reader_tests.dropped WHERE id = 3");
        }

        await using var sources = ReaderDatabase.Sources();
        foreach (var beyond in new object[] { 1e300, 1e29, -1e29, 1e-30 })
        {
            var refused = await Assert.ThrowsAsync<MapvoltException>(async () =>
                await sources
                    .Get("city")
                    .InspectAsync(layer with { Filter = new Compare("cost", CompareOperator.Less, beyond) }, Ct)
            );
            Assert.Equal(ErrorKind.InvalidParameter, refused.Kind);
        }
    }

    /// <summary>
    /// PostgreSQL 17 has no LIKE for a collation in which different texts are equal, and says so only when a row reaches
    /// the test. So the source refuses it from what the inspection read. The table is gone before the question: an
    /// answer from the database would be "the table has changed".
    /// </summary>
    [Theory]
    [InlineData("reader_tests.any_case_names", "plain")]
    [InlineData("reader_tests.any_case_names", "typed")]
    [InlineData("reader_tests.any_case_view", "plain")]
    [InlineData("reader_tests.any_case_view", "typed")]
    [InlineData("reader_tests.any_case_view", "joined")]
    public async Task Like_on_a_nondeterministic_collation_is_refused_before_any_query(string table, string column)
    {
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.any_case_names CASCADE;
            DROP DOMAIN IF EXISTS reader_tests.any_case_text;
            DROP COLLATION IF EXISTS reader_tests.any_case;
            CREATE COLLATION reader_tests.any_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
            CREATE DOMAIN reader_tests.any_case_text AS text COLLATE reader_tests.any_case;
            CREATE TABLE reader_tests.any_case_names (id int PRIMARY KEY, plain text COLLATE reader_tests.any_case,
                                             typed reader_tests.any_case_text, geom geometry(Point, 3857));
            INSERT INTO reader_tests.any_case_names VALUES (1, 'Ada', 'Ada', 'SRID=3857;POINT(1 1)'), (2, 'Bob', 'Bob', 'SRID=3857;POINT(2 2)');
            CREATE VIEW reader_tests.any_case_view AS SELECT id, plain, typed, plain || '' AS joined, geom FROM reader_tests.any_case_names;
            """
        );
        await using var asked = await Asked.StartAsync(Layers.Layer(table, key: ["id"]));
        Assert.Equal("1", await asked.IdsAsync(new Compare(column, CompareOperator.Equal, "ADA")));
        await ReaderDatabase.RunAsync("DROP TABLE reader_tests.any_case_names CASCADE");

        foreach (
            var filter in new RowFilter[]
            {
                new Like(column, "A%", true),
                new Like(column, "a%", false),
                new Not(new Or([new IsNull(column), new Like(column, "%", false)])),
            }
        )
        {
            var error = await asked.FailsAsync(ErrorKind.InvalidParameter, filter);
            Assert.Contains(
                $"column {column} uses a nondeterministic collation",
                error.Message,
                StringComparison.Ordinal
            );
        }

        await asked.SaysThatTheTableHasChangedAsync(new Compare(column, CompareOperator.Equal, "ADA"));
    }
}
