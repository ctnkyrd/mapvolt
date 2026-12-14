using Mapvolt.Core;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Rules 5 and 6: who is asked, and how often. The tests count questions and never look at the time, so a slow machine
/// changes nothing.
/// </summary>
public sealed class SilentSourceCallsTests
{
    private const int Parallelism = 8;

    private static string[] Names(string prefix, int count) =>
        [.. Enumerable.Range(0, count).Select(i => $"{prefix}{i:000}")];

    private static string Document(IEnumerable<string> names, string source = "city") =>
        string.Concat(names.Select(n => Layer(n, source)));

    // ---- a source that answers is always asked ----

    [Fact]
    public async Task Unchanged_layers_of_a_source_that_answers_are_asked_for_once_each_and_get_the_new_facts()
    {
        var names = Names("l", 40);
        var text = Head + Document(names);
        var running = await Running(text);
        var world = new SilentSourceWorld();

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid);
        Assert.Equal(names, world.Asked);
        Assert.All(result.Snapshot.InOrder, l => Assert.Equal(RowsNow, l.Facts.EstimatedRows));
    }

    [Fact]
    public async Task A_column_that_is_gone_is_found_although_the_layer_did_not_change_and_another_source_is_silent()
    {
        var text = Head + Layer("lakes") + Layer("fields", "land", Filled("#112233", "{ class: wheat }"));
        var running = await Running(text);
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Answer = _ => FakeSource.Facts([new AttributeColumn("id", AttributeType.Int64, [])]);

        var result = await world.Compile(text, running);

        Assert.Contains("layer fields (table t.fields) has no column \"class\"", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task Only_the_silent_source_falls_back()
    {
        string[] dead = Names("c", 60),
            alive = Names("f", 60);
        var text = Head + string.Concat(dead.Zip(alive, (d, a) => Layer(d) + Layer(a, "land")));
        var running = await Running(text);
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(alive, world.AskedOf("land"));
        Assert.InRange(world.AskedOf("city").Length, 1, Parallelism);
        Assert.All(result.Snapshot.InOrder, l =>
            Assert.Equal(l.Definition.Source == "city" ? RowsBefore : RowsNow, l.Facts.EstimatedRows)
        );
    }

    // ---- a dead source is asked once ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dead_source_with_500_layers_is_asked_at_most_as_often_as_questions_run_side_by_side(bool known)
    {
        var text = Head + Document(Names("l", 500));
        var running = await Running(known ? text : Head);
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Delay = _ => TimeSpan.FromMilliseconds(50);

        var result = await world.Compile(text, running);

        Assert.InRange(world.Asked.Length, 1, Parallelism);
        Assert.Equal(known, result.IsValid);
        Assert.Equal(["city"], result.SilentSources);
        if (known)
        {
            Assert.Equal(500, result.Snapshot!.InOrder.Length);
            Assert.Equal(world.Kept("city", 500), Assert.Single(result.Warnings).Message);
        }
        else
        {
            // The list of errors ends at 100. Most of these layers were never asked and show the message of another one.
            Assert.Equal(101, result.Errors.Length);
            Assert.All(result.Errors.Take(100), e =>
                Assert.Equal(world.Refused(e.Path["layers.".Length..]), e.Message)
            );
        }
    }

    [Fact]
    public async Task A_layer_that_was_not_asked_shows_the_message_of_the_first_in_the_document_not_of_the_first_in_time()
    {
        var text = Head + Document(Names("l", 60));
        var running = await Running(Head);
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Delay = layer => TimeSpan.FromMilliseconds(layer.Name == "l000" ? 200 : 20);

        var result = await world.Compile(text, running);

        Assert.InRange(world.Asked.Length, 1, Parallelism);
        Assert.Equal(60, result.Errors.Length);
        Assert.All(result.Errors, e => Assert.Equal(world.Refused(e.Path["layers.".Length..]), e.Message));
    }

    [Fact]
    public async Task Layers_that_answered_before_the_source_died_keep_the_new_facts()
    {
        var names = Names("l", 100);
        var text = Head + Document(names);
        var running = await Running(text);
        var questions = 0;
        var answered = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var world = new SilentSourceWorld
        {
            Silence = layer =>
            {
                if (Interlocked.Increment(ref questions) > 3)
                {
                    return ErrorKind.SourceUnavailable;
                }

                answered[layer.Name] = true;
                return null;
            },
        };

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(3, answered.Count);
        Assert.InRange(world.Asked.Length, 4, 3 + Parallelism);
        Assert.All(result.Snapshot.InOrder, l =>
            Assert.Equal(answered.ContainsKey(l.Definition.Name) ? RowsNow : RowsBefore, l.Facts.EstimatedRows)
        );
        Assert.Equal(world.Kept("city", 97), Assert.Single(result.Warnings).Message);
    }

    [Fact]
    public async Task Busy_counts_only_for_its_own_layer()
    {
        var names = Names("l", 100);
        var text = Head + Document(names);
        var running = await Running(text);
        var world = new SilentSourceWorld
        {
            // The first one, so that all others could be skipped by mistake.
            Silence = layer => layer.Name == "l000" ? ErrorKind.Busy : null,
            Delay = layer => TimeSpan.FromMilliseconds(layer.Name == "l000" ? 0 : 5),
        };

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(names, world.Asked);
        Assert.All(result.Snapshot.InOrder, l =>
            Assert.Equal(l.Definition.Name == "l000" ? RowsBefore : RowsNow, l.Facts.EstimatedRows)
        );
        Assert.Equal(["city"], result.SilentSources);
        Assert.Equal(world.Kept("city", 1), Assert.Single(result.Warnings).Message);
    }

    [Fact]
    public async Task A_source_that_is_busy_for_every_layer_is_asked_for_every_layer()
    {
        var names = Names("l", 40);
        var text = Head + Document(names);
        var running = await Running(text);
        var world = Without(ErrorKind.Busy, "city");

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(names, world.Asked);
    }

    [Fact]
    public async Task The_next_compile_asks_the_source_again()
    {
        var names = Names("l", 20);
        var text = Head + Document(names);
        var running = await Running(text);
        var silent = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running);
        Assert.True(silent.IsValid, string.Join("\n", silent.Errors));
        var world = new SilentSourceWorld();

        var result = await world.Compile(text, new RunningConfiguration(Parse(text), silent.Snapshot), revision: 3);

        Assert.True(result.IsValid);
        Assert.Equal(names, world.Asked);
        Assert.All(result.Snapshot.InOrder, l => Assert.Equal(RowsNow, l.Facts.EstimatedRows));
        Assert.Empty(result.SilentSources);
        Assert.Empty(result.Warnings);
    }
}
