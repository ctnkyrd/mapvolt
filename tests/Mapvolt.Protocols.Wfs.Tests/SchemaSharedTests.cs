using System.Globalization;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// A request of 100 characters can ask for thousands of columns, so they are written once per snapshot. Alone, because
/// one test looks at the memory.
/// </summary>
[Collection(nameof(CacheTests.Alone))]
public sealed class SchemaSharedTests(ITestOutputHelper output)
{
    private static Snapshot Document(string column, int layers = 3, int columns = 1) =>
        Snapshot(
            null,
            [
                .. Enumerable
                    .Range(0, layers)
                    .Select(layer =>
                        Layer($"layer{layer}")
                            .Table([
                                .. Enumerable
                                    .Range(0, columns)
                                    .Select(i => new AttributeColumn($"{column}{i}", AttributeType.Text)),
                            ])
                    ),
            ]
        );

    /// <summary>Equal means the same place in the memory, not the same content.</summary>
    [Fact]
    public void Every_answer_of_a_snapshot_has_the_same_bytes()
    {
        var snapshot = Document("a");
        var schemas = new Schemas(snapshot);
        FeatureType[] types = [.. FeatureTypes.Visible(snapshot)];

        var all = schemas.Of([.. types]);
        var turned = schemas.Of([types[2], types[0]]);
        var found = schemas.Of([FeatureTypes.Find(snapshot, "mapvolt:layer2")!]);

        Assert.All(turned, piece => Assert.Contains(all, other => other.Equals(piece)));
        Assert.All(found, piece => Assert.Contains(turned, other => other.Equals(piece)));
        Assert.DoesNotContain(all, piece => new Schemas(snapshot).Of([.. types]).Any(other => other.Equals(piece)));
    }

    [Fact]
    public async Task A_request_costs_no_copy()
    {
        const int Requests = 20;
        await using var server = TestServer.Start();
        server.Snapshots.Current = Document("a_name_of_usual_length_", layers: 20, columns: 1_000);
        var size = await ReadAsync();
        Assert.True(size > 1_000_000);
        await ReadAsync();
        var before = GC.GetTotalAllocatedBytes(precise: true);

        for (var i = 0; i < Requests; i++)
        {
            Assert.Equal(size, await ReadAsync());
        }

        var share = (double)(GC.GetTotalAllocatedBytes(precise: true) - before) / Requests / size;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{share:0.000} of {size} bytes per request"));
        Assert.True(share < 0.25, $"A request allocates {share:0.000} of the schema.");

        // In small pieces, because a large buffer of the client would hide the server.
        async Task<long> ReadAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            await using var body = await server.Client.GetStreamAsync($"/wfs?{TestServer.DescribeFeatureType}", ct);
            var piece = new byte[4096];
            long length = 0;
            for (int read; (read = await body.ReadAsync(piece, ct)) > 0; length += read) { }
            return length;
        }
    }

    /// <summary>The revision stays the same when a layer comes back with another table.</summary>
    [Fact]
    public async Task The_schema_follows_the_snapshot_there_and_back()
    {
        await using var server = TestServer.Start();
        foreach (var column in new[] { "before", "before", "afterwards", "before" })
        {
            var schema = await server.GetSchemaAsync("&TYPENAMES=layer1", Document(column));

            Assert.Contains($"name=\"{column}0\"", schema, StringComparison.Ordinal);
        }
    }
}
