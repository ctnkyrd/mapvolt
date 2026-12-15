using Microsoft.Extensions.Logging;
using static Mapvolt.Protocols.Wfs.Tests.FeatureServer;
using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 32 for hits: the count ends when the client leaves, not at the deadline.</summary>
public sealed class LeaveDuringCountTests
{
    [Fact]
    public async Task A_client_that_leaves_during_the_count_leaves_nothing_behind()
    {
        var limits = Document.Server.Limits with { Deadline = TimeSpan.FromHours(1) };
        await using var server = Start(Document with { Server = Document.Server with { Limits = limits } });
        var asked = new TaskCompletionSource();
        server.Source.BeforeRows = async ct =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var request = server.Client.GetAsync($"/wfs?{Get}&RESULTTYPE=hits", leave.Token);
        await Task.WhenAny(asked.Task, request);
        Assert.True(asked.Task.IsCompleted, "The source was never asked.");
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await TestServer.UntilAsync(() => server.Finished == 1, "the end of a count whose client left");
        server.AssertIdle();
        Assert.DoesNotContain(server.Log.OfMapvolt, line => line.Level >= LogLevel.Information);
    }
}
