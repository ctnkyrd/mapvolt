using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// The types of a snapshot are made once. A request that names many layers only looks them up. Alone, because it
/// looks at the memory.
/// </summary>
[Collection(nameof(CacheTests.Alone))]
public sealed class TypeLookupTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Naming_many_layers_costs_no_columns_per_request()
    {
        const int Layers = 3_600;
        const int Requests = 5;
        AttributeColumn[] columns =
        [
            .. Enumerable.Range(0, 60).Select(i => new AttributeColumn($"column{i}", AttributeType.Text)),
        ];
        string[] chosen = [.. columns.Select(column => column.Name).Reverse()]; // a list of the document
        await using var server = TestServer.Start();
        server.Snapshots.Current = Snapshot(
            null,
            [.. Enumerable.Range(0, Layers).Select(i => Layer($"l{i}").Table(columns, properties: chosen))]
        );
        var query =
            $"{TestServer.DescribeFeatureType}&TYPENAMES={string.Join(',', Enumerable.Range(0, Layers).Select(i => $"l{i}"))}";
        await HeadAsync();
        var before = GC.GetTotalAllocatedBytes(precise: true);

        for (var i = 0; i < Requests; i++)
        {
            await HeadAsync();
        }

        var bytes = (GC.GetTotalAllocatedBytes(precise: true) - before) / Requests;
        output.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes per request of {query.Length} characters")
        );
        // The names themselves cost about 200 KB. Making the types again cost 23 MB.
        Assert.InRange(bytes, 0, 2_000_000);

        async Task HeadAsync()
        {
            using var response = await server.SendAsync(HttpMethod.Head, query);
            Assert.Equal(200, (int)response.StatusCode);
        }
    }
}
