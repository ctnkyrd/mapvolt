using Mapvolt.Core;
using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>The line about a page that failed says what the client reads, so an operator sees the layer.</summary>
public sealed class FailedPageLogTests
{
    private const string Sentence = "Source city, layer parcels: the database reported an error.";

    [Theory]
    [InlineData(ErrorKind.Busy)]
    [InlineData(ErrorKind.SourceUnavailable)]
    public async Task The_line_has_the_request_id_our_text_and_the_cause(ErrorKind kind)
    {
        await using var server = Start();
        server.Source.Error = new MapvoltException(kind, Sentence, new TimeoutException("the cause"));

        var error = await server.GetErrorAsync(Get, 503);

        Assert.StartsWith(Sentence, error.Text, StringComparison.Ordinal);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        var line = Assert.Single(server.Log.OfMapvolt, l => l.Level >= LogLevel.Information);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains(Assert.Single(server.RequestIds), line.Text, StringComparison.Ordinal);
        Assert.Contains(Sentence, line.Text, StringComparison.Ordinal);
        Assert.Contains("the cause", line.Text, StringComparison.Ordinal);
    }
}
