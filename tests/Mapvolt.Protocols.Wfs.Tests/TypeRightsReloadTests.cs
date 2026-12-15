using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.TypeRights;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The rights of one snapshot never meet the layers or the clients of another. What each snapshot answers is asked while
/// nothing changes; later every answer must be the one of the snapshot whose revision it shows.
/// </summary>
public sealed class TypeRightsReloadTests
{
    private const string Guest = "guest";

    /// <summary>
    /// Even: the lakes belong to planning, the roads are public. Odd: the other way round, and there is a guest. In
    /// every second pair the lakes cannot be read.
    /// </summary>
    private static readonly Snapshot[] _snapshots = [.. Enumerable.Range(0, 8).Select(Make)];

    private static readonly (string Query, string? Client)[] _questions =
    [
        .. from query in new[]
        {
            GetCapabilities,
            Describe(),
            Describe("lakes"),
            Features("lakes"),
            Features("roads", "&RESULTTYPE=hits"),
            Features("lakes", "&COUNT=1&STARTINDEX=1&OUTPUTFORMAT=application/json"),
        }
        from client in new[] { null, Planning, Surveyors, Guest }
        select (query, client),
    ];

    private static Snapshot Make(int i)
    {
        var (own, everybody) = i % 2 == 0 ? ("lakes", "roads") : ("roads", "lakes");
        var snapshot = Full()
            .WithClients(i % 2 == 0 ? [Planning, Surveyors] : [Planning, Surveyors, Guest])
            .WithAccess(own, (Planning, LayerRights.Features), (Surveyors, LayerRights.Map))
            .WithAccess(everybody, (Everybody, LayerRights.Features));
        snapshot = i % 4 < 2 ? snapshot : snapshot.Without(["lakes"]);
        return snapshot with { Revision = i, Server = Samples.Server($"Title {i}") };
    }

    private static async Task<Dictionary<(long Revision, string Query, string? Client), string>> QuietAsync()
    {
        var answers = new Dictionary<(long, string, string?), string>();
        foreach (var snapshot in _snapshots)
        {
            await using var server = TestServer.Start(); // a new one, so nothing is left of another snapshot
            server.Snapshots.Current = snapshot;
            foreach (var (query, client) in _questions)
            {
                answers[(snapshot.Revision, query, client)] = await server.TranscriptAsync(query, client);
            }
        }
        var lakes = Features("lakes");
        Assert.Equal("401", StatusOf(answers[(0, lakes, null)]));
        Assert.Equal("200", StatusOf(answers[(0, lakes, Planning)]));
        Assert.Equal("400", StatusOf(answers[(0, lakes, Surveyors)]));
        Assert.Equal("200", StatusOf(answers[(1, lakes, null)]));
        Assert.Equal("503", StatusOf(answers[(2, lakes, Planning)]));
        Assert.Equal("403", StatusOf(answers[(2, lakes, Guest)]));
        return answers;
    }

    private static long RevisionOf(string transcript) =>
        long.Parse(
            transcript.Split('\n').Single(line => line.StartsWith("Mapvolt-Revision: "))["Mapvolt-Revision: ".Length..],
            CultureInfo.InvariantCulture
        );

    [Fact]
    public async Task While_the_document_changes_all_the_time_every_answer_fits_its_revision()
    {
        var quiet = await QuietAsync();
        await using var server = TestServer.Start();
        server.Snapshots.Current = _snapshots[0];

        var requests = Task.WhenAll(Enumerable.Range(0, 8).Select(AskAsync));
        for (var i = 0; !requests.IsCompleted; i++)
        {
            server.Snapshots.Current = _snapshots[i % _snapshots.Length];
            await Task.Yield();
        }
        await requests;
        // Every layer that was read belongs to one of the snapshots, and no snapshot gives a reader a hidden one.
        var layers = _snapshots.SelectMany(snapshot => snapshot.InOrder).ToHashSet(ReferenceEqualityComparer.Instance);
        Assert.All(server.Source.Queries, query => Assert.Contains(query.Layer, layers));

        async Task AskAsync(int start)
        {
            await Task.Yield();
            for (var i = start; i < start + 300; i++)
            {
                var (query, client) = _questions[i % _questions.Length];
                var answer = await server.TranscriptAsync(query, client);
                Assert.Equal(quiet[(RevisionOf(answer), query, client)], answer);
            }
        }
    }

    /// <summary>
    /// The same without luck: the document changes after each read of it, while the host is asked, while the address is
    /// made and before the rows come.
    /// </summary>
    [Fact]
    public async Task A_change_in_the_middle_of_a_request_mixes_nothing()
    {
        var quiet = await QuietAsync();
        await using var server = TestServer.Start();
        var (clientOf, next, asked) = (server.ClientOf, 0, 0);
        void Change() => server.Snapshots.Current = _snapshots[++next % _snapshots.Length];
        server.ClientOf = context =>
        {
            asked++;
            Change();
            var client = clientOf(context);
            Change();
            return client;
        };
        server.Snapshots.AfterRead = Change;
        server.PublicAddress = (_, _) =>
        {
            Change();
            return TestServer.DefaultAddress;
        };
        server.Source.BeforeRows = _ =>
        {
            Change();
            return Task.CompletedTask;
        };
        for (var i = 0; i < 4 * _questions.Length; i++)
        {
            server.Source.Queries.Clear();
            server.Snapshots.Current = _snapshots[(next = i / 4) % _snapshots.Length];
            var (query, client) = _questions[i % _questions.Length];
            var answer = await server.TranscriptAsync(query, client);
            var revision = RevisionOf(answer);
            Assert.Equal(quiet[(revision, query, client)], answer);
            var own = _snapshots[(int)revision].InOrder.ToHashSet(ReferenceEqualityComparer.Instance);
            Assert.All(server.Source.Queries, read => Assert.Contains(read.Layer, own));
        }
        Assert.Equal(4 * _questions.Length, asked); // once per request: two questions could have two answers
    }
}
