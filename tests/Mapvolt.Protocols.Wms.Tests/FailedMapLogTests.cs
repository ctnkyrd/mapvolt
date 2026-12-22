using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wms.Tests;

/// <summary>The line about a map that failed says what the client reads, so an operator sees the layer.</summary>
public sealed class FailedMapLogTests
{
    private const string Sentence = "Source city, layer parcels: the database reported an error.";

    [Theory]
    [InlineData(ErrorKind.LimitReached, 200)]
    [InlineData(ErrorKind.Busy, 503)]
    [InlineData(ErrorKind.SourceUnavailable, 503)]
    public async Task The_line_has_the_request_id_our_text_and_the_cause(ErrorKind kind, int status)
    {
        await using var server = TestServer.Start();
        server.Renderer.Before = _ => throw new MapvoltException(kind, Sentence, new TimeoutException("the cause"));
        foreach (var query in new[] { Samples.Map130, Samples.Map111 })
        {
            var (_, text) = await server.GetErrorAsync(query, status);
            var id = text[(text.LastIndexOf(' ') + 1)..];

            var line = Assert.Single(server.Log.Lines, l =>
                l.Level == LogLevel.Warning && l.Text.Contains(id, StringComparison.Ordinal)
            );
            Assert.Contains(Sentence, line.Text, StringComparison.Ordinal);
            Assert.Contains(kind.ToString(), line.Text, StringComparison.Ordinal);
            Assert.Contains("the cause", line.Text, StringComparison.Ordinal);
        }
    }
}
