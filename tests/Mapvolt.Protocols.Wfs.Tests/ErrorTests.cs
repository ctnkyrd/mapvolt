using System.Text.RegularExpressions;
using Mapvolt.Core;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Errors that no parameter causes. <see cref="TestServer.ReadErrorAsync"/> checks form and headers of every error.
/// </summary>
public sealed class ErrorTests
{
    [Theory]
    [InlineData(TestServer.GetCapabilities)]
    [InlineData("SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=parcels")]
    [InlineData("")]
    public async Task Without_a_snapshot_everything_is_503(string query)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = null;

        Assert.Equal(
            new OwsError(
                "NoApplicableCode",
                null,
                // The sentence of the WMS.
                "The server is starting and has no active configuration yet. Try again in a few seconds."
            ),
            await server.GetErrorAsync(query, 503)
        );

        server.Snapshots.Current = Samples.Full();
        await server.GetDocumentAsync();
    }

    [Fact]
    public async Task An_internal_error_shows_a_request_id_and_nothing_from_inside()
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) => throw new InvalidOperationException("Host=db;Password=secret");

        var error = await server.GetErrorAsync(TestServer.GetCapabilities, 500);

        Assert.Equal(("NoApplicableCode", null), (error.Code, error.Locator));
        Assert.DoesNotContain("secret", error.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", error.Text, StringComparison.Ordinal);
        // The form of the ids of Kestrel, as in the WMS.
        var id = Regex.Match(error.Text, "[0-9A-Z]+:[0-9A-F]{8}").Value;
        Assert.NotEqual("", id);
        await TestServer.UntilAsync(
            () =>
                server.Log.OfMapvolt.Any(line =>
                    line.Level == LogLevel.Error
                    && line.Text.Contains(id, StringComparison.Ordinal)
                    && line.Text.Contains("InvalidOperationException", StringComparison.Ordinal)
                ),
            "a line in the log with the request id and the cause"
        );
    }

    /// <summary>No configuration can do this today. A wrong name would put every feature in a wrong place.</summary>
    [Theory]
    [InlineData("ESRI:102100")]
    [InlineData("CRS:84")]
    [InlineData("EPSG:")]
    public async Task A_system_without_a_number_of_epsg_is_an_error_and_never_another_system(string id)
    {
        await using var server = TestServer.Start();
        server.Snapshots.Current = Samples.Snapshot(null, Samples.Layer("a", Samples.Tm30 with { Id = id }));

        await server.GetErrorAsync(TestServer.GetCapabilities, 500);

        await TestServer.UntilAsync(
            () => server.Log.OfMapvolt.Any(line => line.Text.Contains($"{id} is no", StringComparison.Ordinal)),
            "a line in the log with the name of the system"
        );
        server.Snapshots.Current = Samples.Full(); // the failure is not kept
        await server.GetDocumentAsync();
    }

    [Theory]
    [InlineData(ErrorKind.Busy)]
    [InlineData(ErrorKind.SourceUnavailable)]
    public async Task A_busy_server_is_503_with_our_text_and_without_the_cause(ErrorKind kind)
    {
        await using var server = TestServer.Start();
        server.PublicAddress = (_, _) =>
            throw new MapvoltException(kind, "Try again in a moment.", new TimeoutException("text of the driver"));

        var error = await server.GetErrorAsync(TestServer.GetCapabilities, 503);

        Assert.Equal(("NoApplicableCode", null), (error.Code, error.Locator));
        Assert.StartsWith("Try again in a moment.", error.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("driver", error.Text, StringComparison.Ordinal);
    }

    /// <summary>Markup, control characters, half a surrogate pair, a noncharacter and broken escapes.</summary>
    [Theory]
    [InlineData("REQUEST=%3C/ows:ExceptionText%3E%26%22%27]]%3E%01%0A%ED%A0%80%C4%B0%C5%9F%EF%BF%BE%zz%")]
    [InlineData("REQUEST=%00")]
    [InlineData("REQUEST=GetCapabilities&SERVICE=%01%3C%26")]
    [InlineData("REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=%01&TYPENAMES=%02%3C")]
    [InlineData("REQUEST=GetCapabilities&ACCEPTVERSIONS=%1F%F0%9F%97%BA")]
    public async Task Foreign_text_never_breaks_the_report(string query)
    {
        await using var server = TestServer.Start();

        await server.GetErrorAsync(query);
        // A long text with a pair of surrogates across every place where somebody could cut it.
        var error = await server.GetErrorAsync($"{query}{string.Concat(Enumerable.Repeat("a%F0%9F%97%BA", 1500))}");

        Assert.True(error.Text.Length < 500, error.Text);
    }

    [Fact]
    public async Task A_client_that_leaves_is_not_an_error()
    {
        await using var server = TestServer.Start();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.PublicAddress = (context, _) =>
        {
            arrived.TrySetResult();
            context.RequestAborted.WaitHandle.WaitOne(TimeSpan.FromSeconds(60));
            context.RequestAborted.ThrowIfCancellationRequested();
            return TestServer.DefaultAddress;
        };
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var request = server.Client.GetAsync($"/wfs?{TestServer.GetCapabilities}", leave.Token);
        var first = await Task.WhenAny(arrived.Task, request);
        Assert.True(first == arrived.Task, "The answer came without a question for the public address.");
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of the request");
        Assert.DoesNotContain(server.Log.Lines, line => line.Level >= LogLevel.Warning);
        server.PublicAddress = (_, _) => TestServer.DefaultAddress;
        await server.GetDocumentAsync();
    }
}
