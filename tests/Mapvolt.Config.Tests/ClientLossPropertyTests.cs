using Mapvolt.Core;
using static Mapvolt.Config.Tests.LossWorld;

namespace Mapvolt.Config.Tests;

/// <summary>What must hold between any two documents, on random ones with a fixed seed.</summary>
public sealed class ClientLossPropertyTests
{
    private static T[] Some<T>(Random random, int least, params T[] of)
    {
        random.Shuffle(of);
        return of[..random.Next(least, of.Length + 1)];
    }

    private static async Task<Snapshot> RandomAsync(Random random)
    {
        var clients = Some(random, 0, "city", "portal");
        string Layer(string name)
        {
            string[] who = [.. Some(random, 1, [LayerDefinition.Public, .. clients])];
            var access = string.Join(", ", who.Select(w => $"{w}: {Some(random, 1, "all", "map", "features")[0]}"));
            var styles = Some(random, 1, "day", "night").Select(s => $"{s}: {{ rules: [{{ fill: \"#102030\" }}] }}");
            return $"{name}: services: [{string.Join(", ", Some(random, 1, "wms", "wfs"))}]"
                + (clients.Length == 0 ? "" : $", access: {{ {access} }}")
                + $", styles: {{ {string.Join(", ", styles)} }}"
                + (random.Next(2) == 0 ? "" : $", properties: [{string.Join(", ", Some(random, 1, "name", "kind"))}]");
        }
        string[] layers = [.. Some(random, 0, "roads", "lakes", "stops").Select(Layer)];
        string[] extra = Some(random, 0, "height", "id"); // sometimes no table has a key
        return await OfAsync(string.Join(", ", clients), layers, _ => ["name", "kind", .. extra]);
    }

    /// <summary>One thing that one person can do with a layer. Who: "public" is everybody without a key.</summary>
    private sealed record Use(string Layer, string Who, LayerRights Right, string? What)
    {
        /// <summary>The losses that each say alone that this is gone.</summary>
        public IEnumerable<string> SaidBy =>
            [
                $"client {Who}",
                $"layer {Layer}",
                $"service {Layer} {Right}",
                $"right {Layer} {Who} {Right}",
                .. What is null ? [] : new[] { $"{(Right == LayerRights.Map ? "style" : "column")} {Layer} {What}" },
            ];
    }

    private static HashSet<Use> Uses(Snapshot snapshot, IEnumerable<string> clients)
    {
        var uses =
            from layer in snapshot.InOrder
            let definition = layer.Definition
            from who in clients.Prepend(LayerDefinition.Public)
            from right in new[] { LayerRights.Map, LayerRights.Features }
            let service = right == LayerRights.Map ? LayerServices.Wms : LayerServices.Wfs
            where definition.Services.HasFlag(service) && definition.RightsOf(who).HasFlag(right)
            where right == LayerRights.Map || layer.Facts.Key.Length > 0
            let parts = right == LayerRights.Map
                ? layer.Styles.Select(s => s.Name)
                : definition.Properties ?? layer.Facts.Columns.Select(c => c.Name)
            from what in parts.Prepend(null)
            select new Use(definition.Name, who, right, what);
        return [.. uses];
    }

    [Fact]
    public async Task Every_loss_is_true_and_every_use_that_is_gone_has_a_loss()
    {
        const int Seed = 20261222;
        var random = new Random(Seed);
        var kinds = new HashSet<string>();
        for (var pair = 0; pair < 2000; pair++)
        {
            var (before, after) = (await RandomAsync(random), await RandomAsync(random));
            Assert.Empty(Lost(before, before with { Revision = 2 }));
            var lost = Lost(before, after);
            var shown = $"Seed {Seed}, pair {pair}, losses: {string.Join("; ", lost)}. Wrong: ";
            // The keys of a client that is gone open nothing, unless the document has no clients any more.
            var known = after.Clients.Count == 0 ? before.Clients : before.Clients.Where(after.Clients.Contains);
            var (had, has) = (Uses(before, before.Clients), Uses(after, known));
            var gone = had.Except(has).ToList();

            foreach (var use in gone)
            {
                var said = use.SaidBy.Append($"right {use.Layer} public {use.Right}").Intersect(lost);
                Assert.True(said.Any(), $"{shown}nothing says that this is gone: {use}");
            }
            foreach (var loss in lost.Where(l => l.Split(' ')[0] != "client"))
            {
                Assert.True(gone.Any(u => u.SaidBy.Contains(loss)), $"{shown}nobody could use this before: {loss}");
                Assert.False(has.Any(u => u.SaidBy.Contains(loss)), $"{shown}somebody still can: {loss}");
                var alone = lost.Contains($"layer {loss.Split(' ')[1]}") ? 1 : int.MaxValue;
                Assert.True(
                    lost.Count(l => l.Split(' ')[1] == loss.Split(' ')[1]) <= alone,
                    $"{shown}said twice: {loss}"
                );
            }
            kinds.UnionWith(lost.Select(l => l.Split(' ')[0]));
        }
        Assert.Equal(["client", "column", "layer", "right", "service", "style"], kinds.Order());
    }
}
