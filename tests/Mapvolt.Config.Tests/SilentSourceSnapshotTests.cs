using System.Text;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The snapshot that comes out. The measure is the snapshot of a source that answers and whose tables did not
/// change: silence may be seen in the warnings, never in the snapshot.
/// </summary>
public sealed class SilentSourceSnapshotTests
{
    private static string Rules(int conditions)
    {
        var rules = new StringBuilder("    styles:\n      default:\n        rules:\n");
        for (var i = 0; i < conditions; i++)
        {
            rules.Append($"          - when: {{ class: v{i} }}\n            fill: \"#ffffff\"\n");
        }

        return rules.ToString();
    }

    private static readonly string Before =
        Head
        + Layer("lakes", body: "    filter: { class: [lake, pond] }\n" + Filled("#112233"))
        + Layer("plain")
        + Layer("many", body: Rules(33))
        + Layer("quiet", body: "    overview: off\n" + Rules(33)) // as many, and no warning
        + Layer("fields", "land");

    public static TheoryData<string, string> Changes() =>
        new()
        {
            { "nothing", Before },
            { "a colour", Before.Replace("#112233", "#445566") },
            { "a condition", Before.Replace("\"#112233\"\n", "\"#112233\"\n            when: { class: lake }\n") },
            { "the order of a list in a filter", Before.Replace("[lake, pond]", "[pond, lake]") },
            {
                "one more style",
                Before.Replace(
                    "    styles:\n",
                    "    styles:\n      night: { opacity: 0.5, rules: [{ fill: \"#000000\" }] }\n"
                )
            },
            { "the first style of a layer", Before.Replace(Layer("plain"), Layer("plain", body: Filled("#778899"))) },
            { "no style any more", Before.Replace(Filled("#112233"), "") },
            {
                "more conditions than an overview allows",
                Before.Replace(Layer("plain"), Layer("plain", body: Rules(34)))
            },
            { "fewer conditions again", Before.Replace(Rules(33), Rules(32)) },
            { "still too many conditions", Before.Replace(Rules(33), Rules(40)) },
            { "an overview after all", Before.Replace("    overview: off\n", "") },
            { "no overview any more", Before.Replace(Layer("many"), Layer("many", body: "    overview: off\n")) },
            {
                "every key that the inspection does not read",
                Before.Replace(
                    Layer("plain"),
                    Layer(
                        "plain",
                        body: "    title: Göller\n    abstract: Göl\n    services: [wms]\n    refresh: 2h\n    overview: { finest: 9 }\n"
                    )
                )
            },
            { "another order of the layers", Head + Layer("plain") + Layer("fields", "land") },
            { "the title of the server", "server: { title: Göller }\n" + Before },
        };

    private static SilentSourceWorld Answering() => new() { Answer = _ => Facts(RowsBefore) };

    private static SilentSourceWorld Silent()
    {
        var world = Without(ErrorKind.SourceUnavailable, "city");
        world.Answer = _ => Facts(RowsBefore);
        return world;
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task The_snapshot_is_the_one_of_a_source_that_answers(string change, string text)
    {
        Assert.True(change == "nothing" || text != Before, "the change changes nothing");
        var running = await Running(Before);

        var expected = await Answering().Compile(text, running, revision: 7);
        var actual = await Silent().Compile(text, running, revision: 7);

        Assert.True(expected.IsValid, string.Join("\n", expected.Errors));
        Assert.True(actual.IsValid, string.Join("\n", actual.Errors));
        Assert.Equal(Dump(expected.Snapshot), Dump(actual.Snapshot));
        Assert.Equal(expected.Warnings, actual.Warnings.Where(w => w.Path != "sources.city"));
    }

    [Fact]
    public async Task The_layer_has_the_new_definition_styles_and_build_digest()
    {
        var running = await Running(Before);
        var text = Before
            .Replace("[lake, pond]", "[pond, lake]")
            .Replace("\"#112233\"\n", "\"#445566\"\n            when: { class: pond }\n");

        var result = await Silent().Compile(text, running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var layer = result.Snapshot.Layers["lakes"];
        Assert.Equal(new object[] { "pond", "lake" }, Assert.IsType<AnyOf>(layer.Definition.Filter).Values.ToArray());
        Assert.Equal(new Rgba(0x44, 0x55, 0x66, 255), layer.Styles[0].Rules[0].Fill);
        Assert.Equal([new Compare("class", CompareOperator.Equal, "pond")], layer.Conditions);
        Assert.NotEqual(running.Snapshot.Layers["lakes"].BuildDigest, layer.BuildDigest);
        Assert.Equal(Parse(text).Digest, result.Snapshot.Digest);
        Assert.Equal(2, result.Snapshot.Revision);
        Assert.Same(layer, result.Snapshot.InOrder[0]);
    }

    [Fact]
    public async Task The_running_snapshot_stays_as_it_was()
    {
        var running = await Running(Before);
        var before = Dump(running.Snapshot);

        var accepted = await Silent().Compile(Before.Replace(Rules(33), Rules(40)), running);
        var refused = await Silent().Compile(Before + Layer("new"), running);

        Assert.True(accepted.IsValid, string.Join("\n", accepted.Errors));
        Assert.False(refused.IsValid);
        Assert.Equal(before, Dump(running.Snapshot));
    }

    [Fact]
    public async Task Several_documents_in_a_row_while_the_source_is_silent_leave_no_trace()
    {
        var running = await Running(Before);
        string[] texts = [Before.Replace(Rules(33), Rules(40)), Before.Replace(Rules(33), Rules(35)), Before];
        foreach (var text in texts)
        {
            var result = await Silent().Compile(text, running);
            Assert.True(result.IsValid, string.Join("\n", result.Errors));
            running = new RunningConfiguration(Parse(text), result.Snapshot);
        }

        var expected = await Answering().Compile(Before, null);

        Assert.Equal(Dump(expected.Snapshot), Dump(running.Snapshot));
    }
}
