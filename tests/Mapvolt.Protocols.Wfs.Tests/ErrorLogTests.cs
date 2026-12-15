using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>A mistake of the client or an outage never writes a line; an error of ours writes one warning.</summary>
public sealed class ErrorLogTests
{
    private const string Mark = "zq7x";

    [Theory]
    [InlineData("&TYPENAMES=nothing", 400)]
    [InlineData("&OUTPUTFORMAT=x", 400)]
    [InlineData("&RESULTTYPE=x", 400)]
    [InlineData("&COUNT=x", 400)]
    [InlineData("&STARTINDEX=9223372036854775807&COUNT=1", 400)]
    [InlineData("&BBOX=3,2,1,4", 400)]
    [InlineData("&BBOX=1,2,3,4&FILTER=%3Cx", 400)]
    [InlineData("&SRSNAME=EPSG:9999", 400)]
    [InlineData("&PROPERTYNAME=nothing", 400)]
    [InlineData("&BBOX=1,2,3,4,EPSG:9999", 400)]
    [InlineData("&FILTER=%3Cx", 400)]
    [InlineData("&SORTBY=a", 400)]
    [InlineData("&QUERY=a", 400)]
    [InlineData("&COUNT=1&COUNT=2", 400)]
    [InlineData("&OUTPUTFORMAT=json&COUNT=1&STARTINDEX=0", 200)]
    [InlineData("&OUTPUTFORMAT=json", 400)] // S11 with page_features 3 and four rows
    [InlineData("away", 503)]
    [InlineData("busy", 503)]
    [InlineData("limit", 400)]
    [InlineData("no place", 400)]
    public async Task Answers_to_the_client_write_no_line(string more, int status)
    {
        await using var server = Start(Filters.Document with { Server = Samples.Server(pageFeatures: 3) }, rows: 4);
        server.Source.Rows =
        [
            .. server.Source.Rows.Select(row => new Dictionary<string, string?>(row) { ["ad"] = Mark }),
        ];
        switch (more)
        {
            case "away":
                server.Snapshots.Current = Filters.Document.Without(["parcels"]);
                break;
            case "busy":
                server.Source.Error = new MapvoltException(ErrorKind.Busy, "Busy.");
                break;
            case "limit":
                server.Source.Error = new MapvoltException(ErrorKind.LimitReached, "Limit.");
                break;
            case "no place":
                server.Projection.HasNoPlace = true;
                more = "&SRSNAME=EPSG:4326";
                break;
        }
        var query = $"{Get}&foo={Mark}" + (more is "away" or "busy" or "limit" ? "" : more);

        using var response = await server.GetAsync(query);
        _ = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(status, (int)response.StatusCode);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
        server.AssertIdle();
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("stored")]
    [InlineData("no key")]
    [InlineData("throws")]
    public async Task An_error_of_ours_writes_one_warning_without_the_row(string reason)
    {
        await using var server = Start();
        server.Source.Rows =
        [
            .. server.Source.Rows.Select(row => new Dictionary<string, string?>(row) { ["ad"] = Mark }),
        ];
        switch (reason)
        {
            case "invalid":
                server.Source.Error = new MapvoltException(ErrorKind.InvalidParameter, "Our text.");
                break;
            case "stored":
                server.Source.Unreadable = 1;
                break;
            case "no key":
                server.Source.Rows[0]["id"] = null;
                break;
            case "throws":
                server.Source.Error = new InvalidOperationException("Broken.");
                break;
        }

        using var response = await server.GetAsync($"{Get}&foo={Mark}");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(500, (int)response.StatusCode);
        Assert.DoesNotContain(Mark, body, StringComparison.Ordinal);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        var line = Assert.Single(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
        Assert.Contains(Assert.Single(server.RequestIds), line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Mark, line.Text, StringComparison.Ordinal);
        Assert.True(line.Level == LogLevel.Warning || reason is "throws" or "invalid", $"{line.Level}: {line.Text}");
        server.AssertIdle();
    }
}
