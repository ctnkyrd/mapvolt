using System.Text;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// A document with very many sources costs time before the first table is asked. The limit of a plan and a client that
/// leaves count there too. No database is asked.
/// </summary>
public sealed class PlanLimitTests : IAsyncLifetime
{
    private readonly RevisionFolder _folder = new();
    private readonly WebApplication _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PlanLimitTests() =>
        _app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", _folder.Path]);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _folder.Dispose();
    }

    private ChangeDesk Desk(TimeProvider? time = null)
    {
        var services = _app.Services;
        return new ChangeDesk(
            services.GetRequiredService<Config.RevisionStore>(),
            services.GetRequiredService<Config.RevisionWriter>(),
            services.GetRequiredService<RevisionGate>(),
            services.GetRequiredService<LiveConfigurations>(),
            services.GetRequiredService<ConfigurationFactory>(),
            services.GetRequiredService<IProjection>(),
            services.GetRequiredService<ILogger<ChangeDesk>>(),
            time
        );
    }

    private string Sources(int count)
    {
        _folder.Write("connection", "Host=127.0.0.1;Port=1;Database=none;Username=nobody;Password=Zitrone77");
        var text = new StringBuilder("version: 1\nsources:\n");
        for (var i = 0; i < count; i++)
        {
            text.Append($"  s{i}: {{ type: postgis, connection: \"file:{_folder.File("connection")}\" }}\n");
        }
        return text.ToString();
    }

    /// <summary>Without the check these sources take about 10 s, and the server says all the time that a plan is running.</summary>
    [Fact]
    public async Task A_client_that_leaves_ends_the_work_for_many_sources()
    {
        await using var desk = Desk();
        var text = Sources(4000);
        using var client = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var left = Task.Run(() => desk.PlanAsync(text, client.Token), Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.WaitAsync(TimeSpan.FromSeconds(2.5), Ct));
        Assert.True(client.IsCancellationRequested);
        Assert.Equal(ChangeOutcome.Valid, (await desk.PlanAsync("version: 1\n", Ct)).Outcome);
    }

    /// <summary>A password would be the answer if the sources were prepared to their end.</summary>
    [Fact]
    public async Task The_limit_counts_for_the_sources_too()
    {
        var text = Sources(1) + "# Zitrone77\n";
        await using var desk = Desk();
        Assert.Equal(ChangeOutcome.HoldsPassword, (await desk.PlanAsync(text, Ct)).Outcome);

        await using var late = Desk(new TimeIsOver());

        Assert.Equal(ChangeOutcome.TooSlow, (await late.PlanAsync(text, Ct)).Outcome);
    }

    /// <summary>Whatever is waited for has passed already.</summary>
    private sealed class TimeIsOver : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
