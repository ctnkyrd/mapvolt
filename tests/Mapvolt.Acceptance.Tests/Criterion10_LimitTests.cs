using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Mapvolt.Acceptance.Tests.Support;
using Mapvolt.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 10: a map that reaches a limit ends with the sentences of section 8 and never with a part of the picture.
/// </summary>
[Trait("Criterion", "10")]
public sealed partial class Criterion10_LimitTests(TestDatabase database)
{
    /// <summary>crowd has exactly 1,000 rows and compass 2; zigzags has 16,000 rows of at least 1,029 bytes.</summary>
    private static readonly string Layers = """
          crowd:
            source: city
            table: mapvolt_acceptance.crowd
            key: id
            extent: [3600000, 4800000, 3600256, 4800256]
            styles: { default: { rules: [ { symbol: { shape: square, size: 4, fill: "#d02010" } } ] } }
          zigzags:
            source: city
            table: mapvolt_acceptance.zigzags
            key: id
            extent: [3600000, 4800000, 3600256, 4800256]
            overview: off
            styles: { default: { rules: [ { stroke: { color: "#1040c0", width: 1 } } ] } }
          compass:
            source: city
            table: mapvolt_acceptance.compass
            styles: { default: { rules: [ { fill: "#d02010" } ] } }
          gate:
            source: city
            table: mapvolt_acceptance.gate
            styles: { default: { rules: [ { fill: "#d02010" } ] } }
        """;

    [Fact]
    public async Task A_map_with_exactly_as_many_rows_as_allowed_is_drawn()
    {
        await using var server = await StartAsync("live_rows: 1002");

        var map = await server.GetMapAsync(MapQuery.Of("crowd", "compass"));

        // The first point lies at 10 246 and the last one at 205 126.
        Assert.Equal(Pixel.Of("#d02010"), map[10, 246]);
        Assert.Equal(Pixel.Of("#d02010"), map[205, 126]);
    }

    [Theory]
    [InlineData(1001, "1,001")]
    [InlineData(999, "999")]
    public async Task One_row_more_ends_the_map_with_the_sentence_of_section_8(int limit, string written)
    {
        await using var server = await StartAsync($"live_rows: {limit}");

        var error = await server.GetErrorAsync(MapQuery.Of("compass", "crowd"));

        Assert.Equal(HttpStatusCode.OK, error.Status);
        Assert.Equal("InvalidParameterValue", error.Code);
        Assert.Equal(
            $"This map contains more than {written} features, most of them in layer crowd. "
                + "Zoom in, or ask the operator for a scale range.",
            error.Text
        );
    }

    /// <summary>All waiting rows need 16.5 MB by the numbers of section 8, so a limit of 8 MB is reached half way.</summary>
    [Fact]
    public async Task Waiting_rows_above_the_memory_limit_end_the_map_with_the_sentence_of_section_8()
    {
        await using var server = await StartAsync("waiting_bytes: 8000000");

        var error = await server.GetErrorAsync(MapQuery.Of("zigzags"));

        Assert.Equal(HttpStatusCode.OK, error.Status);
        Assert.Equal("InvalidParameterValue", error.Code);
        var sentence = MemorySentence().Match(error.Text);
        Assert.True(sentence.Success, error.Text);
        Assert.InRange(
            int.Parse(sentence.Groups["rows"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture),
            1,
            15_999
        );
        // 8 MB, or 7.6 if somebody counts in steps of 1,024.
        Assert.InRange(double.Parse(sentence.Groups["limit"].Value, CultureInfo.InvariantCulture), 7, 8.5);

        // The map ended, not the server: the next one is right.
        var map = await server.GetMapAsync(MapQuery.Of("compass"));
        Assert.Equal(Pixel.Of("#d02010"), map[60, 36]);
    }

    /// <summary>
    /// The table is locked, so its query would never end. The deadline ends the map, and the query with it.
    /// </summary>
    [Fact]
    public async Task A_query_beyond_the_deadline_gives_503_with_Retry_After()
    {
        await using var server = await StartAsync("deadline: 1s");
        await using var gate = await database.LockAsync("mapvolt_acceptance.gate");
        var watch = Stopwatch.StartNew();

        var error = await server.GetErrorAsync(MapQuery.Of("gate"));

        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 5);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Null(error.Code);
        Assert.NotNull(error.RetryAfter);
        await gate.UntilWaitingAsync(
            waiting => waiting == 0,
            TimeSpan.FromSeconds(1),
            "The query of a map that has ended must end too"
        );
    }

    /// <summary>The test takes the whole share of the maps through the contract of Core, as other requests would.</summary>
    [Fact]
    public async Task No_memory_left_by_other_requests_gives_503_with_Retry_After()
    {
        await using var server = await StartAsync("deadline: 3s");
        var budget = server.Services.GetService<IMemoryBudget>();
        Assert.True(budget is not null, "The server does not register IMemoryBudget, so the test cannot fill it.");
        using (budget.TryOpen(MemoryShare.Maps, MemoryProbe.LargestLease(budget)))
        {
            var error = await server.GetErrorAsync(MapQuery.Of("compass"));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
            Assert.Null(error.Code);
            Assert.NotNull(error.RetryAfter);
            Assert.StartsWith("The server is busy.", error.Text, StringComparison.Ordinal);
        }

        var map = await server.GetMapAsync(MapQuery.Of("compass"));
        Assert.Equal(Pixel.Of("#d02010"), map[60, 36]);
    }

    private Task<TestServer> StartAsync(string limit)
    {
        _ = database.ConnectionString;
        return TestServer.StartAsync(Documents.WithLayers(Layers, $"limits: {{ {limit} }}"));
    }

    [GeneratedRegex(
        @"^Layer zigzags: (?<rows>\d{1,3}(,\d{3})*) features read, then the memory limit of one map "
            + @"\((?<limit>\d+(\.\d+)?) Mi?B\) was reached\. Zoom in, or ask the operator for a scale range\.$"
    )]
    private static partial Regex MemorySentence();
}
