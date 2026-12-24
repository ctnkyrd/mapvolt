using System.Collections.Frozen;
using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>Snapshots of small documents, and what clients lose between two of them as short sentences.</summary>
internal static class LossWorld
{
    /// <summary>What a table has when a test does not say it. Its key is id; a table without id has no key.</summary>
    public static readonly string[] Columns = ["id", "name", "height"];

    /// <param name="clients">Names with a comma; empty: the document has no clients.</param>
    /// <param name="layers">"roads: services: [wms]": the name, and the body in flow style without braces.</param>
    public static async Task<Snapshot> OfAsync(
        string clients,
        string[] layers,
        Func<string, string[]>? columns = null,
        string server = ""
    )
    {
        var keys = clients.Length == 0 ? "" : $"clients: {{ {clients.Replace(",", ": {},")}: {{}} }}\n";
        var head = $"version: 1\n{server}sources: {{ city: {{ type: postgis, connection: 'env:CITY_DB' }} }}\n{keys}";
        string Line(string[] l) => $"  {l[0]}: {{ source: city, table: t.{l[0]}{(l[1] == "" ? "" : ", ")}{l[1]} }}\n";
        var body = string.Concat(layers.Select(l => Line(l.Split(": ", 2))));
        var text = head + (layers.Length == 0 ? "" : "layers:\n") + body;
        LayerFacts Facts(string layer)
        {
            var has = columns?.Invoke(layer) ?? Columns;
            var facts = FakeSource.Facts([.. has.Select(c => new AttributeColumn(c, AttributeType.Text))]);
            return facts with { Key = has.Contains("id") ? ["id"] : [] };
        }
        var result = await SnapshotCompiler.CompileAsync(
            ComparisonDocs.Parse(text),
            1,
            new FakeSources(new FakeSource { Behaviour = (layer, _) => new(Facts(layer.Name)) }),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );
        Assert.True(result.IsValid, string.Join("\n", result.Errors) + "\n" + text);
        return result.Snapshot;
    }

    /// <summary>The snapshot with another definition of this layer, also one that no document can say.</summary>
    public static Snapshot With(this Snapshot snapshot, string name, Func<LayerDefinition, LayerDefinition> change)
    {
        ImmutableArray<CompiledLayer> layers =
        [
            .. snapshot.InOrder.Select(l =>
                l.Definition.Name == name ? l with { Definition = change(l.Definition) } : l
            ),
        ];
        return snapshot with { InOrder = layers, Layers = layers.ToFrozenDictionary(l => l.Definition.Name) };
    }

    /// <summary>The snapshot in which these layers are off, as after a start while their source is down.</summary>
    public static Snapshot Off(this Snapshot snapshot, params string[] names)
    {
        ImmutableArray<CompiledLayer> on = [.. snapshot.InOrder.Where(l => !names.Contains(l.Definition.Name))];
        return snapshot with
        {
            InOrder = on,
            Layers = on.ToFrozenDictionary(l => l.Definition.Name),
            Unavailable =
            [
                .. snapshot
                    .InOrder.Select((l, i) => new UnavailableLayer(i, l.Definition, l.Styles, null, "Away."))
                    .Where(l => names.Contains(l.Definition.Name)),
            ],
        };
    }

    /// <summary>
    /// The losses as sentences: "layer roads", "service roads Features", "right roads public Map". Maps go with WMS and
    /// features with WFS. A loss of both rights at once is two sentences, so one record or two are the same here.
    /// </summary>
    public static string[] Lost(Snapshot before, Snapshot after)
    {
        var losses = ClientLosses.Between(before, after);
        Assert.False(losses.IsDefault);
        string[] said = [.. losses.SelectMany(Say)];
        Assert.Equal(said.Distinct(), said);
        return said;
    }

    public static IEnumerable<string> Say(ClientLoss loss)
    {
        var isPart = loss.Kind is LossKind.Client || (loss.Kind is LossKind.Crs && loss.Layer is null);
        Assert.Equal(isPart, loss.Layer is null);
        Assert.Equal(isPart || loss.Kind is LossKind.Crs or LossKind.Style or LossKind.Column, loss.Name is not null);
        Assert.Equal(loss.Kind is LossKind.Service or LossKind.Right, loss.Right != LayerRights.None);
        Assert.True(loss.Client is null || loss.Kind is LossKind.Right or LossKind.Client, $"{loss}");
        var kind = $"{loss.Kind}".ToLowerInvariant() + (isPart ? "" : $" {loss.Layer}");
        var who = loss.Kind == LossKind.Right ? $" {loss.Client ?? LayerDefinition.Public}" : "";
        return loss.Name is not null
            ? [$"{kind} {loss.Name}"]
            : new[] { LayerRights.None, LayerRights.Map, LayerRights.Features }
                .Where(r => (r & loss.Right) != 0 || r == loss.Right)
                .Select(r => r == LayerRights.None ? kind : $"{kind}{who} {r}");
    }
}
