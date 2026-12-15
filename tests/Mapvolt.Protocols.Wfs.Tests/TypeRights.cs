using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Documents that name clients, built by hand, requests for them, and answers as one text.</summary>
internal static partial class TypeRights
{
    public const string Planning = "planning";
    public const string Surveyors = "surveyors";
    public const string Everybody = LayerDefinition.Public;

    public const string GetCapabilities = "SERVICE=WFS&REQUEST=GetCapabilities";

    public const string NothingIsPublic =
        "This service needs an access key. Send it as the password of HTTP Basic or as a Bearer token.";

    public const string Stranger =
        "The access key is valid, but the active configuration does not name its client. "
        + "Ask the operator of this server.";

    public const string NoOption =
        "WfsOptions has no public Client option of type Func<HttpContext, string?>, so the WFS cannot learn who asks.";

    /// <summary>Without names: every type that the client may take.</summary>
    public static string Describe(string? names = null) =>
        "SERVICE=WFS&VERSION=2.0.0&REQUEST=DescribeFeatureType" + (names is null ? "" : $"&TYPENAMES={names}");

    public static string Features(string names, string more = "") =>
        $"SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES={names}{more}";

    /// <summary>A FILTER in the form of version 2.0, encoded for the address.</summary>
    public static string Filter(string inner) =>
        "&FILTER="
        + Uri.EscapeDataString($"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\">{inner}</fes:Filter>");

    public static string Equal(string property, string value) =>
        Filter(
            $"<fes:PropertyIsEqualTo><fes:ValueReference>{property}</fes:ValueReference>"
                + $"<fes:Literal>{value}</fes:Literal></fes:PropertyIsEqualTo>"
        );

    /// <summary>The samples, and the lakes have columns, so that a filter and PROPERTYNAME can name them.</summary>
    public static Snapshot Full()
    {
        var full = Samples.Full();
        var lakes = full.Layers["lakes"]
            .Table([new("id", AttributeType.Int32), new("name", AttributeType.Text)], GeometryKind.Polygon);
        return full.Of([.. full.InOrder.Select(layer => layer.Definition.Name == "lakes" ? lakes : layer)], []);
    }

    public static FrozenDictionary<string, LayerRights> Access(params (string Who, LayerRights What)[] entries) =>
        entries.ToFrozenDictionary(entry => entry.Who, entry => entry.What, StringComparer.Ordinal);

    public static Snapshot WithClients(this Snapshot snapshot, params string[] names) =>
        snapshot with
        {
            Clients = names.ToFrozenSet(StringComparer.Ordinal),
        };

    /// <summary>The same document with other words about one layer, whether it can be read now or not.</summary>
    public static Snapshot Change(this Snapshot snapshot, string name, Func<LayerDefinition, LayerDefinition> change)
    {
        LayerDefinition Of(LayerDefinition layer) => layer.Name == name ? change(layer) : layer;
        return snapshot.Of(
            [.. snapshot.InOrder.Select(layer => layer with { Definition = Of(layer.Definition) })],
            [.. snapshot.Unavailable.Select(layer => layer with { Definition = Of(layer.Definition) })]
        );
    }

    public static Snapshot WithAccess(this Snapshot snapshot, string name, params (string, LayerRights)[] entries) =>
        snapshot.Change(name, layer => layer with { Access = Access(entries) });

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
    /// Status, headers and body as one text, so that two answers can be compared as a whole. Of Date only the name, and
    /// the time stamp of a page is taken out: they hold times.
    /// </summary>
    public static async Task<string> TranscriptAsync(
        this TestServer server,
        string query,
        string? client = null,
        bool head = false
    )
    {
        Assert.True(client is null || server.CanNameClients, NoOption);
        using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, $"/wfs?{query}");
        request.Headers.Host = "maps.example.org";
        if (client is not null)
        {
            request.Headers.Add(TestServer.ClientHeader, client);
        }
        using var response = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = new StringBuilder($"{(int)response.StatusCode} {response.ReasonPhrase}\n");
        var headers = response.Headers.Concat(response.Content.Headers);
        foreach (var (name, values) in headers.OrderBy(header => header.Key, StringComparer.Ordinal))
        {
            text.Append(name).Append(": ").Append(name == "Date" ? "a time" : string.Join(" | ", values)).Append('\n');
        }
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return text.Append('\n').Append(Stamps().Replace(body, "$1\"a time\"")).ToString();
    }

    /// <summary>A transcript without its body: what HEAD has to give.</summary>
    public static string StartOf(string transcript) =>
        transcript[..(transcript.IndexOf("\n\n", StringComparison.Ordinal) + 2)];

    public static string StatusOf(string transcript) => transcript[..transcript.IndexOf(' ', StringComparison.Ordinal)];

    [GeneratedRegex("(timeStamp\"?[=:] ?)\"[^\"]*\"")]
    private static partial Regex Stamps();
}
