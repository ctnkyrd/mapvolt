using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>What the review of the package tried: long chains, sources that come and go, and keys of the future.</summary>
public sealed class SilentSourceReviewTests
{
    private static string Lines(CompileResult result) => string.Join("\n", result.Errors.Concat(result.Warnings));

    private static string Conditions(int count)
    {
        var rules = new StringBuilder("    styles:\n      default:\n        rules:\n");
        for (var i = 0; i < count; i++)
        {
            rules.Append(
                CultureInfo.InvariantCulture,
                $"          - when: {{ class: v{i} }}\n            fill: \"#ffffff\"\n"
            );
        }

        return rules.ToString();
    }

    // ---- many documents in a row, the result of one is the running of the next ----

    /// <summary>
    /// Sources fall silent and come back at random while only harmless keys change. After every step the snapshot must
    /// be the one of a source that answers with what each layer was last told, and the warnings must not grow.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_long_chain_of_documents_neither_loses_nor_collects_anything(int seed)
    {
        var random = new Random(seed);
        string[] names = ["a", "b", "c", "d", "e", "f"];
        var sourceOf = names.ToDictionary(n => n, n => n[0] % 2 == 0 ? "city" : "land");
        var known = new Dictionary<string, long>();
        RunningConfiguration? running = null;
        var fellBack = 0;
        for (var step = 1; step <= 60; step++)
        {
            string[] overviews = ["", "    overview: off\n", "    overview: { finest: 9 }\n"];
            int[] conditions = [0, 1, 32, 33, 40];
            var order = names.ToArray();
            random.Shuffle(order);
            var text = Head;
            foreach (var name in order)
            {
                var count = conditions[random.Next(conditions.Length)];
                var body =
                    $"    title: title {random.Next(3)}\n"
                    + overviews[random.Next(overviews.Length)]
                    + (count == 0 ? "" : Conditions(count));
                text += Layer(name, sourceOf[name], body);
            }

            // 0: all answer. 1: dead from the start. 2: dies after one answer. 3: one slow table. 4: comes back.
            var moods = new Dictionary<string, int> { ["city"] = random.Next(5), ["land"] = random.Next(5) };
            var questions = new ConcurrentDictionary<string, int>();
            var answered = new ConcurrentDictionary<string, bool>();
            var rows = step * 100L;
            var world = new SilentSourceWorld
            {
                Silence = layer =>
                {
                    var question = questions.AddOrUpdate(layer.Source, 1, (_, n) => n + 1);
                    var silent =
                        running is not null
                        && moods[layer.Source] switch
                        {
                            1 => true,
                            2 => question > 1,
                            3 or 4 => question == 1,
                            _ => false,
                        };
                    return !silent ? null
                        : moods[layer.Source] == 3 ? ErrorKind.Busy
                        : ErrorKind.SourceUnavailable;
                },
                Answer = layer =>
                {
                    answered[layer.Name] = true;
                    return Facts(rows);
                },
            };

            var result = await world.Compile(text, running, revision: step);

            Assert.True(result.IsValid, $"step {step}: {Lines(result)}");
            foreach (var name in answered.Keys)
            {
                known[name] = rows;
            }

            var answering = new SilentSourceWorld { Answer = layer => Facts(known[layer.Name]) };
            var expected = await answering.Compile(text, null, revision: step);
            Assert.Equal(Dump(expected.Snapshot), Dump(result.Snapshot));
            Assert.Equal(
                expected.Warnings,
                result.Warnings.Where(w => !w.Path.StartsWith("sources.", StringComparison.Ordinal))
            );
            string[] sources = ["city", "land"];
            var kept = sources.ToDictionary(
                s => s,
                s => names.Count(n => sourceOf[n] == s && !answered.ContainsKey(n))
            );
            Assert.Equal(sources.Where(s => kept[s] > 0), result.SilentSources);
            Assert.Equal(
                sources.Where(s => kept[s] > 0).Select(s => world.Kept(s, kept[s])),
                result
                    .Warnings.Where(w => w.Path.StartsWith("sources.", StringComparison.Ordinal))
                    .Select(w => w.Message)
            );
            fellBack += kept.Values.Sum();
            running = new RunningConfiguration(Parse(text), result.Snapshot);
        }

        Assert.True(fellBack > 60, $"only {fellBack} layers fell back, so this test shows little");
    }

    // ---- a source that comes and goes, a cancel in the middle ----

    [Fact]
    public async Task A_source_that_comes_back_in_the_middle_gives_each_layer_either_its_new_or_its_old_facts()
    {
        var names = Enumerable.Range(0, 200).Select(i => $"l{i:000}").ToArray();
        var text = Head + string.Concat(names.Select(n => Layer(n)));
        var running = await Running(text);
        for (var round = 0; round < 20; round++)
        {
            var questions = 0;
            var answered = new ConcurrentDictionary<string, bool>();
            var world = new SilentSourceWorld
            {
                Silence = _ => Interlocked.Increment(ref questions) is 5 or 6 ? ErrorKind.SourceUnavailable : null,
                Answer = layer =>
                {
                    answered[layer.Name] = true;
                    return Facts(RowsNow);
                },
            };

            var result = await world.Compile(text, running);

            Assert.True(result.IsValid, Lines(result));
            Assert.All(result.Snapshot.InOrder, l =>
                Assert.Equal(answered.ContainsKey(l.Definition.Name) ? RowsNow : RowsBefore, l.Facts.EstimatedRows)
            );
            Assert.Equal(world.Kept("city", 200 - answered.Count), Assert.Single(result.Warnings).Message);
        }
    }

    [Fact]
    public async Task A_cancel_at_any_question_never_gives_a_result_although_the_source_is_silent()
    {
        var text = Head + string.Concat(Enumerable.Range(0, 30).Select(i => Layer($"l{i}")));
        var running = await Running(text);
        for (var at = 1; at <= 30; at++)
        {
            using var cts = new CancellationTokenSource();
            var questions = 0;
            var world = new SilentSourceWorld
            {
                Silence = _ =>
                {
                    if (Interlocked.Increment(ref questions) == at)
                    {
                        cts.Cancel();
                    }

                    return ErrorKind.Busy; // every layer is asked, so every question is reached
                },
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Compile(text, running, ct: cts.Token));
        }
    }

    [Fact]
    public async Task A_bug_in_one_inspection_is_not_hidden_by_the_others_that_it_stops()
    {
        // The compiler stops the other inspections after the bug. They report that as a connection that broke.
        var text = Head + string.Concat(Enumerable.Range(0, 8).Select(i => Layer($"l{i}")));
        var running = await Running(text);
        for (var round = 0; round < 20; round++)
        {
            var waiting = 0;
            var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new FakeSource
            {
                Behaviour = async (layer, ct) =>
                {
                    if (layer.Name == "l3")
                    {
                        await all.Task.WaitAsync(ct);
                        throw new InvalidOperationException("a bug");
                    }

                    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using var registration = ct.Register(() => stopped.SetResult());
                    if (Interlocked.Increment(ref waiting) == 7)
                    {
                        all.SetResult();
                    }

                    await stopped.Task;
                    throw new MapvoltException(ErrorKind.SourceUnavailable, "The connection broke.");
                },
            };

            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await SnapshotCompiler.CompileAsync(
                    Parse(text),
                    2,
                    new FakeSources(source),
                    new FakeProjection(),
                    TestContext.Current.CancellationToken,
                    running
                )
            );

            Assert.Equal("a bug", thrown.Message);
        }
    }

    // ---- keys of the future ----

    /// <summary>One change for each property of the two records that a source gets, and whether it is harmless.</summary>
    private static readonly (string Property, string Before, string After, bool Harmless)[] LayerProperties =
    [
        ("Name", "  x: { source: city, table: t }\n", "  y: { source: city, table: t }\n", false),
        ("Title", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, title: T }\n", true),
        ("Abstract", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, abstract: A }\n", true),
        ("Source", "  x: { source: city, table: t }\n", "  x: { source: land, table: t }\n", false),
        ("Table", "  x: { source: city, table: t }\n", "  x: { source: city, table: u }\n", false),
        ("Geometry", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, geometry: g }\n", false),
        ("Srid", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, srid: 3857 }\n", false),
        ("Key", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, key: id }\n", false),
        ("Filter", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, filter: { id: 1 } }\n", false),
        (
            "Extent",
            "  x: { source: city, table: t }\n",
            "  x: { source: city, table: t, extent: [0, 0, 1, 1] }\n",
            false
        ),
        ("Services", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, services: [wms] }\n", true),
        (
            "Properties",
            "  x: { source: city, table: t }\n",
            "  x: { source: city, table: t, properties: [id] }\n",
            false
        ),
        ("Refresh", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, refresh: 2h }\n", true),
        ("Overview", "  x: { source: city, table: t }\n", "  x: { source: city, table: t, overview: off }\n", true),
        (
            "FinestLevel",
            "  x: { source: city, table: t, overview: { finest: 8 } }\n",
            "  x: { source: city, table: t, overview: { finest: 9 } }\n",
            true
        ),
        (
            "Access",
            "  x: { source: city, table: t, access: { public: all } }\nclients: { planning: {} }\n",
            "  x: { source: city, table: t, access: { planning: map } }\nclients: { planning: {} }\n",
            true
        ),
        (
            "StyleConditions",
            "  x: { source: city, table: t, styles: { default: { rules: [ { when: { id: 1 }, fill: \"#ffffff\" } ] } } }\n",
            "  x: { source: city, table: t, styles: { default: { rules: [ { when: { id: 2 }, fill: \"#ffffff\" } ] } } }\n",
            true
        ),
    ];

    private static readonly (string Property, string Before, string After)[] SourceProperties =
    [
        ("Name", "type: postgis, connection: env:A", ""),
        ("Connection", "type: postgis, connection: env:A", "type: postgis, connection: env:B"),
        ("Transfer", "type: postgis, connection: env:A", "type: postgis, connection: env:A, transfer: wkb"),
        ("RandomPageCost", "type: postgis, connection: env:A", "type: postgis, connection: env:A, random_page_cost: 3"),
    ];

    /// <summary>
    /// The canonical text is written by hand, so a property that is added to the record and forgotten there would be
    /// invisible: the layer would keep facts of another question. The list of keys of the document does not show a key
    /// below <c>overview</c>; the list of properties does.
    /// </summary>
    [Fact]
    public async Task Every_property_of_a_layer_definition_changes_the_digest_and_only_harmless_ones_keep_the_facts()
    {
        Assert.Equal(
            typeof(LayerDefinition).GetProperties().Select(p => p.Name).Order(),
            LayerProperties.Select(p => p.Property).Order()
        );
        foreach (var (property, before, after, harmless) in LayerProperties)
        {
            LayerDefinition old = Parse(Head + before).Layers[0],
                changed = Parse(Head + after).Layers[0];
            var value = typeof(LayerDefinition).GetProperty(property)!;
            Assert.NotEqual(Dump(value.GetValue(old)), Dump(value.GetValue(changed)));
            Assert.NotEqual(Parse(Head + before).Digest, Parse(Head + after).Digest);

            var running = await Running(Head + before);
            var result = await Without(ErrorKind.SourceUnavailable, "city", "land").Compile(Head + after, running);

            Assert.True(harmless == result.IsValid, $"{property}: {Lines(result)}");
        }
    }

    [Fact]
    public async Task Every_property_of_a_source_definition_changes_the_digest_and_refuses_the_old_facts()
    {
        static string Text(string name, string source) =>
            $"version: 1\nsources:\n  {name}: {{ {source} }}\nlayers:\n" + Layer("lakes", name);

        Assert.Equal(
            typeof(SourceDefinition).GetProperties().Select(p => p.Name).Order(),
            SourceProperties.Select(p => p.Property).Order()
        );
        foreach (var (property, before, after) in SourceProperties)
        {
            var old = Text("city", before);
            var changed = property == "Name" ? Text("town", before) : Text("city", after);
            Assert.NotEqual(Parse(old).Digest, Parse(changed).Digest);

            var result = await Without(ErrorKind.SourceUnavailable, "city", "town")
                .Compile(changed, await Running(old));

            Assert.Equal("layers.lakes", Assert.Single(result.Errors).Path);
        }
    }

    // ---- the lists end at 100 entries ----

    [Fact]
    public async Task A_real_mistake_is_listed_also_behind_100_layers_that_cannot_be_checked_now()
    {
        // "Try again later" would be wrong advice: the document will be refused then, too.
        var running = await Running(Head);
        var text =
            Head
            + string.Concat(Enumerable.Range(0, 100).Select(i => Layer($"l{i}")))
            + Layer("fields", "land", "    key: nope\n");

        var result = await Without(ErrorKind.SourceUnavailable, "city").Compile(text, running);

        Assert.Equal(["city"], result.SilentSources);
        Assert.Contains(result.Errors, e => e.Path == "layers.fields.key");
    }

    [Fact]
    public async Task The_warning_about_a_source_is_there_also_with_100_coordinate_systems_that_are_not_offered()
    {
        var crs = string.Join(", ", Enumerable.Range(0, 100).Select(i => $"\"EPSG:{5000 + i}\""));
        var text = Head.Replace("sources:\n", $"server: {{ crs: [{crs}] }}\nsources:\n") + Layer("lakes");
        var running = await Running(text);
        var world = Without(ErrorKind.SourceUnavailable, "city");

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, Lines(result));
        Assert.Contains(result.Warnings, w => w.Message == world.Kept("city", 1));
    }
}
