using System.Collections.Immutable;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>What kind of thing a client can no longer ask for.</summary>
public enum LossKind
{
    Crs,
    Client,
    Layer,
    Service,
    Right,
    Style,
    Column,
}

/// <summary>Something that a client could use before and cannot use after.</summary>
/// <param name="Kind">What is lost.</param>
/// <param name="Layer">
/// Null for <see cref="LossKind.Client"/> and for a <see cref="LossKind.Crs"/> that every layer loses. With a layer, a
/// system is one that WFS offers for this layer alone.
/// </param>
/// <param name="Name">The system, client, style or column. Null for the other kinds.</param>
/// <param name="Right">
/// For a right and a service only: <see cref="LayerRights.Map"/> goes with WMS, <see cref="LayerRights.Features"/> with
/// WFS. Each is a loss of its own.
/// </param>
/// <param name="Client">For a right: whose it was. Null: everybody without a key.</param>
public sealed record ClientLoss(
    LossKind Kind,
    string? Layer,
    string? Name = null,
    LayerRights Right = LayerRights.None,
    string? Client = null
);

/// <summary>
/// What clients could use before a change and cannot use after it. It knows no rows and no scales, so a filter or a
/// style that hides something is no loss here.
/// </summary>
public static class ClientLosses
{
    private const string NothingLost =
        "Clients can still use every layer, style, service, column and coordinate system, with the same rights. "
        + "What clients get back can change: see the lines above.";

    private static readonly LayerRights[] Each = [LayerRights.Map, LayerRights.Features];

    /// <summary>
    /// The losses from one snapshot to another: coordinate systems, then clients by name, then layers in the order of
    /// the old document.
    /// </summary>
    public static ImmutableArray<ClientLoss> Between(Snapshot before, Snapshot after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var losses = ImmutableArray.CreateBuilder<ClientLoss>();

        var systems = after.PublishedCrs.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        losses.AddRange(
            before
                .PublishedCrs.Where(c => !systems.Contains(c.Id))
                .Select(c => new ClientLoss(LossKind.Crs, null, c.Id))
        );

        // A published system is one of every layer. Its loss is said above, once, and no layer loses one that stays.
        var published = before
            .PublishedCrs.Concat(after.PublishedCrs)
            .Select(c => c.Id)
            .ToHashSet(StringComparer.Ordinal);

        string[] clients = [.. before.Clients.Order(StringComparer.Ordinal)];
        // Without clients in the new document keys are ignored: nobody loses a key, only rights.
        if (after.Clients.Count > 0)
        {
            losses.AddRange(
                clients.Where(c => !after.Clients.Contains(c)).Select(c => new ClientLoss(LossKind.Client, null, c))
            );
            clients = [.. clients.Where(after.Clients.Contains)];
        }

        var now = InOrder(after).ToDictionary(l => l.Definition.Name, StringComparer.Ordinal);
        foreach (var was in InOrder(before))
        {
            var used = was.OfAnybody(before.Clients);
            if (used == LayerRights.None)
            {
                continue;
            }

            var name = was.Definition.Name;
            if (
                !now.TryGetValue(name, out var layer)
                || layer.OfAnybody(after.Clients) == LayerRights.None // nobody may use it any more
            )
            {
                losses.Add(new ClientLoss(LossKind.Layer, name));
                continue;
            }

            Compare(losses, was, layer, used, clients, published);
        }

        return losses.ToImmutable();
    }

    /// <summary>
    /// The losses as text for an operator: one line each, at most <paramref name="maxLines"/>, and a line that counts
    /// the rest.
    /// </summary>
    public static string Describe(ImmutableArray<ClientLoss> losses, int maxLines = 100)
    {
        if (maxLines < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLines),
                maxLines,
                $"maxLines is {maxLines}. Give at least 1: the text shows that many lines of losses and counts the rest."
            );
        }

        if (losses.IsEmpty)
        {
            return NothingLost;
        }

        var text = new StringBuilder("Clients lose:");
        foreach (var loss in losses.Take(maxLines))
        {
            text.Append("\n  ").Append(Line(loss));
        }

        if (losses.Length > maxLines)
        {
            text.Append($"\n  ... and {Show.Count(losses.Length - maxLines, "more line", "more lines")}.");
        }

        return text.ToString();
    }

    /// <summary>A layer that both have and that somebody can still use.</summary>
    private static void Compare(
        ImmutableArray<ClientLoss>.Builder losses,
        Seen was,
        Seen now,
        LayerRights used,
        string[] clients,
        HashSet<string> published
    )
    {
        var name = was.Definition.Name;
        foreach (var right in Each.Where(r => used.HasFlag(r) && !now.Offered.HasFlag(r)))
        {
            losses.Add(new ClientLoss(LossKind.Service, name, Right: right));
        }

        // A right of a service that is gone is said already.
        var everybody = was.Of(null) & ~now.Of(null) & now.Offered;
        Rights(everybody, null);
        foreach (var client in clients)
        {
            Rights(was.Of(client) & ~now.Of(client) & now.Offered & ~everybody, client);
        }

        var kept = used & now.Offered;
        if (kept.HasFlag(LayerRights.Map))
        {
            Names(LossKind.Style, was.Styles.Select(s => s.Name), now.Styles.Select(s => s.Name));
        }

        if (kept.HasFlag(LayerRights.Features))
        {
            // Beside the published systems WFS offers the one of the table. WMS does not.
            if (was.TableCrs is { } crs && now.TableCrs is { } crsNow && crs != crsNow && !published.Contains(crs))
            {
                losses.Add(new ClientLoss(LossKind.Crs, name, crs));
            }

            // A layer that is off has no table facts, so only its properties can say its columns.
            if (was.Columns is { } columns && now.Columns is { } columnsNow)
            {
                Names(LossKind.Column, columns, columnsNow);
            }
        }

        void Rights(LayerRights lost, string? client)
        {
            foreach (var right in Each.Where(r => lost.HasFlag(r)))
            {
                losses.Add(new ClientLoss(LossKind.Right, name, Right: right, Client: client));
            }
        }

        void Names(LossKind kind, IEnumerable<string> old, IEnumerable<string> still)
        {
            var there = still.ToHashSet(StringComparer.Ordinal);
            losses.AddRange(old.Where(n => !there.Contains(n)).Select(n => new ClientLoss(kind, name, n)));
        }
    }

    /// <summary>All layers in the order of the document, also those that are off. Both lists have that order.</summary>
    private static IEnumerable<Seen> InOrder(Snapshot snapshot)
    {
        var (on, off) = (0, 0);
        while (on < snapshot.InOrder.Length || off < snapshot.Unavailable.Length)
        {
            if (
                off < snapshot.Unavailable.Length
                && (on == snapshot.InOrder.Length || snapshot.Unavailable[off].Index <= on + off)
            )
            {
                var layer = snapshot.Unavailable[off++];
                yield return new Seen(layer.Definition, layer.Styles, null);
            }
            else
            {
                var layer = snapshot.InOrder[on++];
                yield return new Seen(layer.Definition, layer.Styles, layer.Facts);
            }
        }
    }

    private static string Line(ClientLoss loss)
    {
        var (layer, name) = (Show.Escape(loss.Layer ?? ""), Show.Escape(loss.Name ?? ""));
        var isMap = loss.Right == LayerRights.Map;
        return loss.Kind switch
        {
            LossKind.Crs => loss.Layer is null
                ? $"coordinate system {name}"
                : $"coordinate system {name} of {layer} (WFS)",
            LossKind.Client => $"client {name}: its keys stop working",
            // In quotes, because a name can be a verb: layer stops.
            LossKind.Layer => $"layer \"{layer}\"",
            LossKind.Service => $"{(isMap ? "WMS" : "WFS")} of {layer}",
            LossKind.Right => (loss.Client is null ? "the public" : $"client {Show.Escape(loss.Client)}")
                + $": {(isMap ? "maps" : "features")} of {layer}",
            LossKind.Style => $"style \"{name}\" of {layer}",
            _ => $"column {name} of {layer} (WFS)",
        };
    }

    /// <summary>A layer as clients see it. Facts: null while the layer is off.</summary>
    private sealed record Seen(LayerDefinition Definition, ImmutableArray<CompiledStyle> Styles, LayerFacts? Facts)
    {
        /// <summary>
        /// The rights that have a service. WFS offers no layer without a key. While a layer is off nobody knows its key,
        /// and it stays offered.
        /// </summary>
        public LayerRights Offered { get; } =
            (Definition.Services.HasFlag(LayerServices.Wms) ? LayerRights.Map : LayerRights.None)
            | (
                Definition.Services.HasFlag(LayerServices.Wfs) && Facts?.Key.IsDefaultOrEmpty != true
                    ? LayerRights.Features
                    : LayerRights.None
            );

        /// <summary>Null: not known, because the layer is off and its document has no <c>srid</c>.</summary>
        public string? TableCrs => Facts?.Crs.Id ?? (Definition.Srid is { } srid ? $"EPSG:{srid}" : null);

        /// <summary>Null: not known, because the layer is off and has no properties.</summary>
        public IEnumerable<string>? Columns => Definition.Properties ?? Facts?.Columns.Select(c => c.Name);

        public LayerRights Of(string? client) => Definition.RightsOf(client) & Offered;

        public LayerRights OfAnybody(IEnumerable<string> clients) =>
            clients.Aggregate(Of(null), (rights, client) => rights | Of(client));
    }
}
