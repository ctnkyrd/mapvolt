using System.Collections.Frozen;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>Documents that name clients, built by hand: no configuration document can do that yet.</summary>
internal static class RightsSamples
{
    public const string Planning = "planning";
    public const string Surveyors = "surveyors";

    public static FrozenDictionary<string, LayerRights> Access(params (string Who, LayerRights What)[] entries) =>
        entries.ToFrozenDictionary(entry => entry.Who, entry => entry.What, StringComparer.Ordinal);

    public static Snapshot WithClients(this Snapshot snapshot, params string[] names) =>
        snapshot with
        {
            Clients = names.ToFrozenSet(StringComparer.Ordinal),
        };

    /// <summary>The same document with other words about one layer, whether it can be drawn now or not.</summary>
    public static Snapshot Change(this Snapshot snapshot, string name, Func<LayerDefinition, LayerDefinition> change)
    {
        LayerDefinition Of(LayerDefinition layer) => layer.Name == name ? change(layer) : layer;
        return snapshot.Of(
            [.. snapshot.InOrder.Select(layer => layer with { Definition = Of(layer.Definition) })],
            [.. snapshot.Unavailable.Select(layer => layer with { Definition = Of(layer.Definition) })]
        );
    }

    public static Snapshot WithAccess(
        this Snapshot snapshot,
        string name,
        params (string Who, LayerRights What)[] entries
    ) => snapshot.Change(name, layer => layer with { Access = Access(entries) });

    /// <summary>The document as if these layers had never been written into it.</summary>
    public static Snapshot Never(this Snapshot snapshot, params string[] names)
    {
        var order = snapshot.InOrder.Select(layer => (layer.Definition.Name, Layer: (object)layer)).ToList();
        foreach (var layer in snapshot.Unavailable)
        {
            order.Insert(layer.Index, (layer.Definition.Name, layer));
        }
        order.RemoveAll(layer => names.Contains(layer.Name));
        // The place of a layer is counted without those that are gone.
        var off = order.Select((layer, i) => layer.Layer is UnavailableLayer known ? known with { Index = i } : null);
        return snapshot.Of(
            [.. order.Select(layer => layer.Layer).OfType<CompiledLayer>()],
            [.. off.OfType<UnavailableLayer>()]
        );
    }

    private static Snapshot Of(this Snapshot snapshot, CompiledLayer[] layers, UnavailableLayer[] unavailable) =>
        snapshot with
        {
            InOrder = [.. layers],
            Layers = layers.ToFrozenDictionary(layer => layer.Definition.Name, StringComparer.Ordinal),
            Unavailable = [.. unavailable],
        };

    /// <summary>
    /// Status, headers and body as one text, so that two answers can be compared as a whole. Of Date and Server-Timing
    /// only the names: they hold times.
    /// </summary>
    public static async Task<string> TranscriptAsync(
        this TestServer server,
        string query,
        string? client = null,
        bool head = false
    )
    {
        using var response = await server.AskAsync(query, "maps.example.org", head, client);
        var text = new StringBuilder($"{(int)response.StatusCode} {response.ReasonPhrase}\n");
        var headers = response.Headers.Concat(response.Content.Headers);
        foreach (var (name, values) in headers.OrderBy(header => header.Key, StringComparer.Ordinal))
        {
            text.Append(name).Append(": ");
            text.Append(name is "Date" or "Server-Timing" ? "a time" : string.Join(" | ", values)).Append('\n');
        }
        var body = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        var isText = response.Content.Headers.ContentType?.MediaType != "image/png";
        return text.Append('\n').Append(isText ? Encoding.UTF8.GetString(body) : Convert.ToHexString(body)).ToString();
    }

    /// <summary>A transcript without its body: what HEAD has to give.</summary>
    public static string StartOf(string transcript) =>
        transcript[..(transcript.IndexOf("\n\n", StringComparison.Ordinal) + 2)];
}
