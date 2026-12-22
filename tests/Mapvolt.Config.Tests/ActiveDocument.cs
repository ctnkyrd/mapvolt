using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>Compiles a document that was accepted before, and checks what must be true of every result.</summary>
internal static class ActiveDocument
{
    public const string DoesNotFit = "It does not fit its table any more; the operator has to check it.";

    /// <summary>A layer that needs the column <c>class</c>. <see cref="OtherColumns"/> does not have it.</summary>
    public const string NeedsClass = "    filter: { class: x }\n";

    public static LayerFacts OtherColumns =>
        FakeSource.Facts([new AttributeColumn("secret_column", AttributeType.Int64)]);

    /// <summary>
    /// For a layer of <c>city</c>. One text for an error of the table, a source that is away and a layer that the round
    /// did not reach: another text would be another snapshot, and which layers a round reaches is chance.
    /// </summary>
    public const string TableSilent = "Its table in source city cannot be read at the moment.";

    public static Dictionary<string, LayerFacts> Known(params string[] names) =>
        names.ToDictionary(n => n, _ => SilentSourceWorld.Facts(SilentSourceWorld.RowsBefore));

    public static MapvoltException Refusal(LayerDefinition layer) =>
        new(ErrorKind.InvalidParameter, $"Table {layer.Table} does not exist.");

    public static async Task<ActiveResult> CompileActive(
        this SilentSourceWorld world,
        string text,
        IReadOnlyDictionary<string, LayerFacts>? known,
        IReadOnlySet<string>? ask = null,
        CancellationToken? ct = null,
        TimeProvider? time = null
    )
    {
        var document = SilentSourceWorld.Parse(text);
        var result = await SnapshotCompiler.CompileActiveAsync(
            document,
            7,
            world,
            new FakeProjection(),
            ct ?? TestContext.Current.CancellationToken,
            known,
            ask,
            time
        );

        var snapshot = result.Snapshot;
        string[] names = [.. document.Layers.Select(l => l.Name)];
        string[] drawn = [.. snapshot.InOrder.Select(l => l.Definition.Name)];
        string[] off = [.. snapshot.Unavailable.Select(l => l.Definition.Name)];
        Assert.Equal((7, document.Digest), (snapshot.Revision, snapshot.Digest));
        Assert.Equal(names.Except(off), drawn); // the order of the document, and no layer twice or lost
        Assert.Equal(names.Except(drawn), off);
        Assert.Equal(off.Select(n => Array.IndexOf(names, n)), snapshot.Unavailable.Select(l => l.Index));
        Assert.Equal(drawn.Order(), snapshot.Layers.Keys.Order());
        Assert.All(snapshot.InOrder, l => Assert.Same(l, snapshot.Layers[l.Definition.Name]));
        Assert.Equal(names.Where(result.Unchecked.Contains), result.Unchecked);
        Assert.Empty(off.Except(result.Unchecked));
        Assert.False(result.Warnings.IsDefault);
        return result;
    }

    /// <summary>What became of a layer: the facts it is drawn on or the reason why it is not, and whether to ask again.</summary>
    public static string Of(this ActiveResult result, string layer) =>
        (
            !result.Snapshot.Layers.TryGetValue(layer, out var drawn)
                ? result.Snapshot.Unavailable.Single(l => l.Definition.Name == layer).Reason
            : drawn.Facts.EstimatedRows == SilentSourceWorld.RowsNow ? "new facts"
            : "known facts"
        ) + (result.Unchecked.Contains(layer) ? ", ask again" : "");
}
