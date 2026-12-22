using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>Which layers of an accepted document can be drawn, and on which facts.</summary>
public sealed class ActiveDocumentTests
{
    private const string Column = "layers.lakes.filter.class";

    [Theory]
    [InlineData("fits", "nothing", "new facts")]
    [InlineData("fits", "fits", "new facts")]
    [InlineData("fits", "other columns", "new facts")]
    [InlineData("other columns", "nothing", DoesNotFit + ", ask again", Column)]
    [InlineData("other columns", "fits", DoesNotFit + ", ask again", Column)]
    [InlineData("refused", "nothing", DoesNotFit + ", ask again", "layers.lakes")]
    [InlineData("refused", "fits", DoesNotFit + ", ask again", "layers.lakes")]
    [InlineData("source down", "fits", "known facts, ask again", "sources.city")]
    [InlineData("source down", "nothing", TableSilent + ", ask again", "sources.city")]
    [InlineData("source down", "other columns", DoesNotFit + ", ask again", "sources.city", Column)]
    [InlineData("busy", "fits", "known facts, ask again", "sources.city")]
    [InlineData("busy", "nothing", TableSilent + ", ask again", "sources.city")]
    [InlineData("busy", "other columns", DoesNotFit + ", ask again", "sources.city", Column)]
    [InlineData("not asked", "fits", "known facts")]
    [InlineData("not asked", "nothing", TableSilent + ", ask again")]
    [InlineData("not asked", "other columns", DoesNotFit + ", ask again", Column)]
    public async Task A_layer_is_drawn_on_new_facts_on_known_facts_or_not_at_all(
        string answer,
        string known,
        string expected,
        params string[] warnings
    )
    {
        var text = Head + Layer("fields", "land") + Layer("lakes", body: NeedsClass) + Layer("woods", "land");
        var world = new SilentSourceWorld
        {
            Silence = l => l.Name == "lakes" ? SilenceOf(answer) : null,
            Answer = l => l.Name == "lakes" ? AnswerOf(answer, l) : Facts(RowsNow),
        };
        var facts = new Dictionary<string, LayerFacts>();
        if (known != "nothing")
        {
            facts["lakes"] = known == "fits" ? Facts(RowsBefore) : OtherColumns;
        }

        var ask = answer == "not asked" ? new HashSet<string> { "fields", "woods" } : null;

        var result = await world.CompileActive(text, facts, ask);

        Assert.Equal(answer != "not asked", world.Asked.Contains("lakes"));
        Assert.Equal(
            ["new facts", expected, "new facts"],
            [result.Of("fields"), result.Of("lakes"), result.Of("woods")]
        );
        Assert.Equal(warnings, result.Warnings.Select(w => w.Path));
    }

    private static readonly string[] _answers = ["fits", "other columns", "refused", "busy"];

    private static ErrorKind? SilenceOf(string answer) =>
        answer switch
        {
            "source down" => ErrorKind.SourceUnavailable,
            "busy" => ErrorKind.Busy,
            _ => null,
        };

    private static LayerFacts AnswerOf(string answer, LayerDefinition layer) =>
        answer switch
        {
            "fits" => Facts(RowsNow),
            "other columns" => OtherColumns,
            _ => throw Refusal(layer),
        };

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Random_documents_keep_their_order_and_every_layer_gets_its_own_result(int seed)
    {
        var random = new Random(seed);
        for (var round = 0; round < 100; round++)
        {
            string[] names = [.. Enumerable.Range(0, random.Next(13)).Select(i => $"l{i}")];
            random.Shuffle(names);
            string[] down = [.. new[] { "city", "land" }.Where(_ => random.Next(3) == 0)];
            var sourceOf = names.ToDictionary(n => n, _ => random.Next(2) == 0 ? "city" : "land");
            var answer = names.ToDictionary(n => n, _ => _answers[random.Next(_answers.Length)]);
            // No document has a layer "ghost" or "L1".
            var known = names
                .Where(_ => random.Next(3) > 0)
                .Append("ghost")
                .Append("L1")
                .ToDictionary(n => n, _ => random.Next(4) == 0 ? OtherColumns : Facts(RowsBefore));
            var ask = random.Next(4) == 0 ? null : names.Where(_ => random.Next(2) == 0).Append("ghost").ToHashSet();
            var world = new SilentSourceWorld
            {
                Silence = l => down.Contains(l.Source) ? ErrorKind.SourceUnavailable : SilenceOf(answer[l.Name]),
                Answer = l => AnswerOf(answer[l.Name], l),
            };

            string Expected(string name)
            {
                var asked = ask?.Contains(name) != false;
                if (asked && !down.Contains(sourceOf[name]) && answer[name] != "busy")
                {
                    return answer[name] == "fits" ? "new facts" : DoesNotFit + ", ask again";
                }

                return !known.TryGetValue(name, out var facts)
                        ? TableSilent.Replace("city", sourceOf[name], StringComparison.Ordinal) + ", ask again"
                    : facts.Columns.All(c => c.Name != "class") ? DoesNotFit + ", ask again"
                    : asked ? "known facts, ask again"
                    : "known facts";
            }

            var text = Head + string.Concat(names.Select(n => Layer(n, sourceOf[n], NeedsClass)));

            var result = await world.CompileActive(text, known, ask);

            Assert.True(ask is null || ask.IsSupersetOf(world.Asked), "a layer was asked for that nobody named");
            Assert.Equal(
                string.Join("\n", names.Select(n => $"{seed}/{round} {n}: {Expected(n)}")),
                string.Join("\n", names.Select(n => $"{seed}/{round} {n}: {result.Of(n)}"))
            );
        }
    }
}
