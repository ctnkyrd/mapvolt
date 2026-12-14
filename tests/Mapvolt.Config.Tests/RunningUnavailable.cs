using Mapvolt.Core;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>A running configuration with layers that are off, and what must be true of every document after it.</summary>
internal static class RunningUnavailable
{
    /// <summary>What runs after a start at which these layers had these states, and nothing was known about them.</summary>
    public static async Task<RunningConfiguration> RunningWith(string text, params (string Layer, string State)[] off)
    {
        var active = await World(off).CompileActive(text, known: null);
        Assert.Equal(
            off.Select(o => o.Layer).ToHashSet(),
            [.. active.Snapshot.Unavailable.Select(l => l.Definition.Name)]
        );
        return new RunningConfiguration(Parse(text), active.Snapshot);
    }

    /// <summary>
    /// States of single layers: "busy", "dropped", "other columns", and "down", which takes the other layers of the
    /// source with it. A layer that is not named fits.
    /// </summary>
    public static SilentSourceWorld World(params (string Layer, string State)[] states)
    {
        string? Of(LayerDefinition layer) => states.FirstOrDefault(s => s.Layer == layer.Name).State;
        return new()
        {
            Silence = l =>
                Of(l) is "down" ? ErrorKind.SourceUnavailable
                : Of(l) is "busy" ? ErrorKind.Busy
                : null,
            Answer = l =>
                Of(l) is "dropped" ? throw ActiveDocument.Refusal(l)
                : Of(l) is "other columns" ? ActiveDocument.OtherColumns
                : Facts(RowsNow),
        };
    }

    public static async Task<CompileResult> Accepted(
        this SilentSourceWorld world,
        string text,
        RunningConfiguration? running
    )
    {
        var before = Dump(running?.Snapshot);

        var result = await world.Compile(text, running);

        Assert.True(result.IsValid, "refused: " + string.Join("\n", result.Errors));
        var snapshot = result.Snapshot;
        string[] names = [.. Parse(text).Layers.Select(l => l.Name)];
        string[] drawn = [.. snapshot.InOrder.Select(l => l.Definition.Name)];
        string[] off = [.. snapshot.Unavailable.Select(l => l.Definition.Name)];
        Assert.Equal(names.Except(off), drawn); // the order of the document, and no layer twice or lost
        Assert.Equal(names.Except(drawn), off);
        Assert.Equal(off.Select(n => Array.IndexOf(names, n)), snapshot.Unavailable.Select(l => l.Index));
        Assert.Equal(drawn.Order(), snapshot.Layers.Keys.Order());
        var definitions = Parse(text).Layers.Where(l => off.Contains(l.Name)); // the new ones, not those that ran
        Assert.Equal(definitions.Select(l => Dump(l)), snapshot.Unavailable.Select(l => Dump(l.Definition)));
        Assert.Equal(names.Where(result.Unchecked.Contains), result.Unchecked);
        Assert.Empty(off.Except(result.Unchecked));
        Assert.Equal(before, Dump(running?.Snapshot)); // what runs stays as it was
        return result;
    }

    /// <summary>The same words as for a start.</summary>
    public static string Of(this CompileResult result, string layer) =>
        new ActiveResult(result.Snapshot!, result.Unchecked, result.Warnings).Of(layer);
}
