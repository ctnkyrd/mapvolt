using System.Collections.Concurrent;
using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wms.Tests.RightsSamples;
using static Mapvolt.Protocols.Wms.Tests.UnavailableLayerSamples;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>
/// The rights of one snapshot never meet the layers or the clients of another. What each snapshot answers is asked while
/// nothing changes; later every answer must be the one of the snapshot whose revision it shows.
/// </summary>
public sealed class RightsReloadTests
{
    private const string Guest = "guest";

    /// <summary>
    /// Even: the lakes belong to planning, the roads are public. Odd: the other way round, and there is a guest. In
    /// every second pair the lakes cannot be drawn.
    /// </summary>
    private static readonly Snapshot[] _snapshots = [.. Enumerable.Range(0, 8).Select(Make)];

    private static readonly (string Query, string? Client)[] _questions =
    [
        .. from version in Versions
        from query in new[] { Capabilities(version), Map(version, "lakes"), Map(version, "roads,parcels") }
        from client in new[] { null, Planning, Surveyors, Guest }
        select (query, client),
    ];

    private static Snapshot Make(int i)
    {
        var (own, everybody) = i % 2 == 0 ? ("lakes", "roads") : ("roads", "lakes");
        var snapshot = Full()
            .WithClients(i % 2 == 0 ? [Planning, Surveyors] : [Planning, Surveyors, Guest])
            .WithAccess(own, (Planning, LayerRights.Map), (Surveyors, LayerRights.Features))
            .WithAccess(everybody, (LayerDefinition.Public, LayerRights.Map));
        snapshot = i % 4 < 2 ? snapshot : snapshot.Without(["lakes"], reason: $"Reason {i}.");
        return snapshot with { Revision = i, Server = Samples.Server($"Title {i}") };
    }

    private static async Task<Dictionary<(string Revision, string Query, string? Client), string>> QuietAsync()
    {
        var answers = new Dictionary<(string, string, string?), string>();
        foreach (var snapshot in _snapshots)
        {
            await using var server = TestServer.Start(); // a new one, so nothing is left of another snapshot
            server.Snapshots.Current = snapshot;
            foreach (var (query, client) in _questions)
            {
                var revision = snapshot.Revision.ToString(CultureInfo.InvariantCulture);
                answers[(revision, query, client)] = await server.TranscriptAsync(query, client);
            }
        }
        var lakes = Map("1.3.0", "lakes");
        Assert.StartsWith("401 ", answers[("0", lakes, null)]);
        Assert.StartsWith("200 ", answers[("1", lakes, null)]);
        Assert.StartsWith("503 ", answers[("2", lakes, Planning)]);
        Assert.StartsWith("403 ", answers[("2", lakes, Guest)]);
        return answers;
    }

    private static string RevisionOf(string transcript) =>
        transcript.Split('\n').Single(line => line.StartsWith("Mapvolt-Revision: "))["Mapvolt-Revision: ".Length..];

    /// <summary>Notes every map whose layers are not those of the snapshot that comes with them.</summary>
    private static ConcurrentQueue<string> Mixed(TestServer server)
    {
        var mixed = new ConcurrentQueue<string>();
        server.Renderer.Instead = (snapshot, request, _) =>
        {
            foreach (var layer in request.Layers.Select(layer => layer.Layer))
            {
                if (!ReferenceEquals(snapshot.Layers.GetValueOrDefault(layer.Definition.Name), layer))
                {
                    mixed.Enqueue($"{layer.Definition.Name} in {snapshot.Revision}");
                }
            }
            return null;
        };
        return mixed;
    }

    [Fact]
    public async Task While_the_document_changes_all_the_time_every_answer_fits_its_revision()
    {
        var quiet = await QuietAsync();
        await using var server = TestServer.Start();
        var mixed = Mixed(server);
        server.Snapshots.Current = _snapshots[0];

        var requests = Task.WhenAll(Enumerable.Range(0, 8).Select(AskAsync));
        for (var i = 0; !requests.IsCompleted; i++)
        {
            server.Snapshots.Current = _snapshots[i % _snapshots.Length];
            await Task.Yield();
        }
        await requests;
        Assert.Empty(mixed);

        async Task AskAsync(int start)
        {
            await Task.Yield();
            for (var i = start; i < start + 500; i++)
            {
                var (query, client) = _questions[i % _questions.Length];
                var answer = await server.TranscriptAsync(query, client);
                Assert.Equal(quiet[(RevisionOf(answer), query, client)], answer);
            }
        }
    }

    /// <summary>The same without luck: the document changes each time when the host is asked in the middle of a request.</summary>
    [Fact]
    public async Task A_change_in_the_middle_of_a_request_mixes_nothing()
    {
        var quiet = await QuietAsync();
        await using var server = TestServer.Start();
        var mixed = Mixed(server);
        var (clientOf, next, asked) = (server.ClientOf, 0, 0);
        void Change() => server.Snapshots.Current = _snapshots[++next % _snapshots.Length];
        server.ClientOf = context =>
        {
            asked++;
            Change();
            var client = clientOf(context);
            Change();
            Change();
            return client;
        };
        server.PictureSide = () =>
        {
            Change();
            return 4096;
        };
        for (var i = 0; i < 4 * _questions.Length; i++)
        {
            server.Snapshots.Current = _snapshots[(next = i / 4) % _snapshots.Length];
            var (query, client) = _questions[i % _questions.Length];
            var answer = await server.TranscriptAsync(query, client);
            Assert.Equal(quiet[(RevisionOf(answer), query, client)], answer);
        }
        Assert.Empty(mixed);
        Assert.Equal(4 * _questions.Length, asked); // once per request: two questions could have two answers
    }
}
