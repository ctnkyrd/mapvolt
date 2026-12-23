using Mapvolt.Config.Tests;
using Mapvolt.Sources.PostGis.Tests;
using Mapvolt.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Mapvolt.Host.Tests.SwitchHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A map that was cancelled has left, but its read runs on while the database is silent. The replaced configuration is not
/// closed before that read has ended, or the next one would open the connections of three.
/// </summary>
public sealed class SwitchEndTests : IClassFixture<SwitchDatabase>, IAsyncLifetime
{
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(4); // the driver itself would wait for a minute
    private readonly RevisionFolder _folder = new();
    private readonly CapturedLog _log = new();
    private readonly StallingProxy _proxy = new(TestDatabase.ConnectionString());
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LiveConfigurations All => _app.Services.GetRequiredService<LiveConfigurations>();

    private string Connection(string name, string text)
    {
        _folder.Write($"documents/{name}", text);
        return _folder.File($"documents/{name}");
    }

    /// <summary>Revision 2 is active, and a cancelled read of revision 1 waits for a silent database.</summary>
    public async ValueTask InitializeAsync()
    {
        _folder.WriteRevision(1, null, Document('a', Connection("a", _proxy.ConnectionString), deadline: 60));
        _folder.Write("active", "1\n");
        _app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", _folder.Path]);
        _app.Services.GetRequiredService<ILoggerFactory>().AddProvider(_log);
        await _app.StartAsync(Ct);
        await LoopRig.UntilAsync(() => All.Current is not null, "the server is up");
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };

        _proxy.FreezeWhenClientSends("switch_tests_a");
        using var leaves = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var map = _client.GetAsync(Map, leaves.Token);
        await _proxy.Frozen.WaitAsync(_soon, Ct);
        await leaves.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => map);
        All.Switch(await BuildAsync(_app.Services, 2, Document('b', Connection("b", TestDatabase.ConnectionString()))));
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        await _app.DisposeAsync();
        _proxy.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public async Task The_replaced_configuration_is_settled_when_its_last_read_has_ended()
    {
        var settled = All.UntilSettledAsync(Ct);
        await Task.Delay(1000, Ct);
        Assert.False(settled.IsCompleted);
        Assert.True(_proxy.Live > 0);
        using (var map = await _client.GetAsync(Map, Ct))
        {
            Assert.Equal((200, "2"), ((int)map.StatusCode, map.Headers.GetValues("Mapvolt-Revision").Single()));
        }

        _proxy.Thaw();

        await settled.WaitAsync(_soon, Ct);
        await LoopRig.UntilAsync(() => _proxy.Live == 0, "the connections are closed");
        Assert.DoesNotContain(_log.Lines, l => l.Text.Contains("could not be closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stop_does_not_wait_for_that_read_and_is_no_error()
    {
        await Task.Delay(500, Ct);

        await _app.StopAsync(Ct).WaitAsync(_soon, Ct);
        await _app.DisposeAsync().AsTask().WaitAsync(_soon, Ct);

        Assert.True(_proxy.Live > 0, "The read had ended, so this shows nothing.");
        Assert.DoesNotContain(_log.Lines, l => l.Text.Contains("could not be closed", StringComparison.Ordinal));
    }
}
