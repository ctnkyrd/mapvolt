using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Many requests at once, some clients leave at any point; at the end nothing is held.</summary>
public sealed class StormTests
{
    private static readonly string[] _variants =
    [
        "&COUNT=50",
        "&COUNT=50&OUTPUTFORMAT=application/geo%2Bjson",
        "&RESULTTYPE=hits",
        "&RESULTTYPE=hits&OUTPUTFORMAT=json",
        "&OUTPUTFORMAT=json",
        "&COUNT=x",
        "&BBOX=1,2,3,4,CRS:84",
        "&SRSNAME=EPSG:4326&COUNT=200&STARTINDEX=100",
        "&FILTER="
            + Uri.EscapeDataString(
                Filters.Wrap(
                    "<fes:Not><fes:BBOX><gml:Envelope srsName=\"CRS:84\"><gml:lowerCorner>1 2</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner></gml:Envelope></fes:BBOX></fes:Not>"
                )
            ),
    ];

    [Fact]
    public async Task Nothing_is_held_after_many_requests_and_clients_that_leave()
    {
        await using var server = Start(rows: 0);
        server.Source.Rows = FakeFeatures.Numbered(300, 2_000);
        const int Count = 120;
        var tasks = Enumerable
            .Range(0, Count)
            .Select(async i =>
            {
                var query = Get + _variants[i % _variants.Length];
                var leave = (i / _variants.Length) % 3; // 0 reads all, 1 leaves after the head, 2 cancels at once
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(
                    TestContext.Current.CancellationToken
                );
                using var request = new HttpRequestMessage(
                    i % 7 == 0 ? HttpMethod.Head : HttpMethod.Get,
                    $"/wfs?{query}"
                );
                try
                {
                    var sending = server.Client.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancel.Token
                    );
                    if (leave == 2)
                    {
                        await cancel.CancelAsync();
                    }
                    using var response = await sending;
                    if (leave == 1)
                    {
                        await using var stream = await response.Content.ReadAsStreamAsync(cancel.Token);
                        _ = await stream.ReadAsync(new byte[1], cancel.Token);
                        return;
                    }
                    var body = await response.Content.ReadAsByteArrayAsync(cancel.Token);
                    if (request.Method == HttpMethod.Get)
                    {
                        Assert.Equal(response.Content.Headers.ContentLength, body.Length);
                    }
                }
                catch (OperationCanceledException) when (leave == 2) { }
                catch (HttpRequestException) when (leave == 2) { }
            });
        await Task.WhenAll(tasks);
        await TestServer.UntilAsync(
            () => server.Finished == server.RequestIds.Count,
            $"the end of all requests, {server.Finished} of {server.RequestIds.Count}"
        );
        await TestServer.UntilAsync(
            () => server.Budget.BytesInUse == 0 && server.Source.OpenQueries == 0,
            "the pages go back"
        );
        Assert.InRange(server.RequestIds.Count, 80, Count);
        Assert.InRange(server.Source.Queries.Count, 40, Count);
        server.AssertIdle();
    }
}
