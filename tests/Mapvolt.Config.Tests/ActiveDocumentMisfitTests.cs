using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>The server ends at its start if a table does not fit, so the result tells that apart from every warning.</summary>
public sealed class ActiveDocumentMisfitTests
{
    private const string Gone = "    key: [secret_key, other_key]\n";

    // 33 conditions are one too many for an overview, which is a warning about a layer that can be drawn.
    private static readonly string _conditions =
        "    styles:\n      default:\n        rules:\n"
        + string.Concat(
            Enumerable.Range(0, 33).Select(i => $"          - {{ when: {{ class: v{i} }}, fill: \"#ffffff\" }}\n")
        );

    [Fact]
    public async Task Only_tables_that_do_not_fit_are_misfits_and_their_texts_are_those_of_a_new_document()
    {
        var text =
            Head
            + Layer("busy", body: _conditions)
            + Layer("gone", body: Gone)
            + Layer("silent", "land", NeedsClass)
            + Layer("dropped");
        LayerFacts Answer(LayerDefinition layer) => layer.Name == "dropped" ? throw Refusal(layer) : Facts(RowsNow);
        var refused = await new SilentSourceWorld { Answer = Answer }.Compile(text, running: null);
        var world = Without(ErrorKind.SourceUnavailable, "land");
        world.Answer = Answer;

        var result = await world.CompileActive(text, known: null);

        Assert.Equal(["gone", "dropped"], result.Misfits);
        Assert.Equal(3, refused.Errors.Length);
        Assert.Equal(refused.Errors, result.Errors);
        Assert.Equal(["gone", "silent", "dropped"], result.Unchecked);
        Assert.Empty(result.Errors.Except(result.Warnings)); // the operator of a running server reads the warnings only
        Assert.Contains(result.Warnings, w => w.Path == "sources.land");
        Assert.Contains(result.Warnings, w => w.Path == "layers.busy");
    }

    /// <summary>The names say which layers are off, so they are never cut. The texts end like every list of errors.</summary>
    [Fact]
    public async Task All_names_are_given_also_if_the_texts_end_at_the_limit()
    {
        string[] names = [.. Enumerable.Range(0, 101).Select(i => $"l{i:000}")];
        var text = Head + string.Concat(names.Select(name => Layer(name)));
        var world = new SilentSourceWorld { Answer = l => throw Refusal(l) };
        var refused = await world.Compile(text, running: null);

        var result = await world.CompileActive(text, known: null);

        Assert.Equal(names, result.Misfits);
        Assert.Equal(101, refused.Errors.Length); // 100 and the line that says so
        Assert.Equal(refused.Errors, result.Errors);
    }

    [Fact]
    public async Task Known_facts_that_do_not_fit_are_a_misfit_although_the_source_is_silent()
    {
        var known = new Dictionary<string, LayerFacts> { ["lakes"] = OtherColumns };

        var result = await Without(ErrorKind.Busy, "city")
            .CompileActive(Head + Layer("lakes", body: NeedsClass) + Layer("ponds"), known);

        Assert.Equal(["lakes"], result.Misfits);
        Assert.Equal("layers.lakes.filter.class", Assert.Single(result.Errors).Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ErrorKind.SourceUnavailable)]
    public async Task Without_a_misfit_both_lists_are_empty(ErrorKind? city)
    {
        var world = new SilentSourceWorld { Silence = _ => city };

        var result = await world.CompileActive(Head + Layer("lakes", body: _conditions), known: null);

        Assert.NotEmpty(result.Warnings);
        Assert.Equal((false, false), (result.Misfits.IsDefault, result.Errors.IsDefault));
        Assert.Empty(result.Misfits);
        Assert.Empty(result.Errors);
    }
}
