using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>An id that a client reads must lead to a line in the log, and the log must not repeat what a client sent.</summary>
public sealed class RequestIdTests
{
    public static TheoryData<ErrorKind, bool> Kinds =>
        [.. Enum.GetValues<ErrorKind>().SelectMany(kind => new[] { (kind, false), (kind, true) })];

    /// <summary>Any kind can come out of the function of the host. Those that the WFS does not expect are a bug: 500.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Every_answer_with_a_request_id_has_its_line_in_the_log(ErrorKind kind, bool hasCause)
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) =>
            throw new MapvoltException(kind, "Our text.", hasCause ? new TimeoutException("text of the driver") : null);
        var status = kind is ErrorKind.Busy or ErrorKind.SourceUnavailable ? 503 : 500;

        var error = await server.GetErrorAsync(TestServer.GetCapabilities, status);

        Assert.DoesNotContain("driver", error.Text, StringComparison.Ordinal);
        var id = Regex.Match(error.Text, @"Request id: (\S+)$").Groups[1].Value;
        if (status == 503 && !hasCause)
        {
            Assert.Equal("", id); // the text says it all, and a busy server must not fill its log
            return;
        }
        Assert.NotEqual("", id);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        Assert.Contains(server.Log.OfMapvolt, line =>
            line.Text.Contains(id, StringComparison.Ordinal)
            && line.Text.Contains(hasCause ? "text of the driver" : "Our text.", StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task The_log_never_holds_an_address_or_a_value_of_the_request()
    {
        const string Mark = "zq7x";
        const string Host = $"{Mark}.example";
        await using var server = TestServer.Start();
        server.PublicAddress = (context, _) => $"http://{context.Request.Host.Value}";
        string[] queries =
        [
            $"{TestServer.GetCapabilities}&{Mark}={Mark}",
            $"REQUEST={Mark}",
            $"REQUEST=GetCapabilities&SERVICE={Mark}",
            $"REQUEST=GetCapabilities&VERSION={Mark}",
            $"REQUEST=GetCapabilities&ACCEPTVERSIONS={Mark}",
            $"REQUEST=GetCapabilities&REQUEST={Mark}%0D%0A{Mark}",
            $"REQUEST=DescribeFeatureType&TYPENAMES={Mark}",
            $"REQUEST=GetFeature&TYPENAMES={Mark}&CQL_FILTER={Mark}",
            $"REQUEST=GetFeature&RESOLVE={Mark}",
        ];
        var sent = 0;
        async Task SendAllAsync()
        {
            foreach (var query in queries)
            {
                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
                {
                    using var response = await server.SendAsync(method, query, Host);
                    sent++;
                }
            }
        }

        await SendAllAsync();
        server.PublicAddress = (_, _) => throw new InvalidOperationException("broken");
        await SendAllAsync();
        server.Snapshots.Current = null;
        await SendAllAsync();
        await TestServer.UntilAsync(() => server.Finished == sent, "the end of all requests");

        // Something was written, or the test says nothing.
        Assert.Contains(server.Log.OfMapvolt, line => line.Text.Contains("broken", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Text.Contains(Mark, StringComparison.Ordinal));
    }
}
