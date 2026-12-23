using Mapvolt.Config;
using Mapvolt.Config.Tests;
using Mapvolt.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// What <c>plan</c> says when the data directory cannot be read, and when it names a revision that no start could serve. The
/// documents have no source, so this needs no database.
/// </summary>
public sealed class PlanStoreTests : IAsyncLifetime
{
    private const string Good = "version: 1\n";
    private readonly RevisionFolder _folder = new();
    private readonly CapturedLog _log = new();
    private WebApplication _app = null!;
    private ChangeDesk _desk = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _desk.DisposeAsync();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        _folder.Dispose();
    }

    private async Task StartAsync(string active)
    {
        _folder.WriteRevision(1, null, active);
        _folder.Write("active", "1\n");
        _app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--data-dir", _folder.Path]);
        var services = _app.Services;
        services.GetRequiredService<ILoggerFactory>().AddProvider(_log);
        var all = services.GetRequiredService<LiveConfigurations>();
        _desk = new ChangeDesk(
            services.GetRequiredService<RevisionStore>(),
            services.GetRequiredService<RevisionWriter>(),
            services.GetRequiredService<RevisionGate>(),
            all,
            services.GetRequiredService<ConfigurationFactory>(),
            services.GetRequiredService<IProjection>(),
            services.GetRequiredService<ILogger<ChangeDesk>>()
        );
        await _app.StartAsync(Ct);
        await LoopRig.UntilAsync(() => all.Current is not null || all.Active.State.IsUnreadable, "the server is up");
    }

    private async Task<(ChangeOutcome, long?, long?, string?)> PlanAsync()
    {
        var answer = await _desk.PlanAsync(Good, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        return (answer.Outcome, answer.ComparedWith, answer.Revision, answer.Reason);
    }

    /// <summary>Another handle that shares nothing makes every open fail, on each system, as a broken disk does.</summary>
    [Theory]
    [InlineData("active", null)]
    [InlineData("revisions/000001.json", 1)]
    [InlineData("revisions/000001.yaml", 1)]
    public async Task An_error_of_the_disk_is_an_answer_and_its_cause_is_in_the_log(string file, int? active)
    {
        await StartAsync(Good);

        using (new FileStream(_folder.File(file), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(
                (ChangeOutcome.StoreUnreadable, 1L, (long?)active, "the disk gave an error"),
                await PlanAsync()
            );
        }

        var line = Assert.Single(_log.Lines, l => l.Level == LogLevel.Warning);
        Assert.IsType<IOException>(line.Error);
        Assert.Equal(ChangeOutcome.Same, (await PlanAsync()).Item1);
    }

    /// <summary>Told to restart, the operator would lose every map.</summary>
    [Theory]
    [InlineData("server: { titel: x }\n", "1 error")]
    [InlineData("server: { titel: x, colour: y }\n", "2 errors")]
    public async Task A_revision_that_no_start_could_serve_is_no_reason_for_a_restart(string wrong, string count)
    {
        await StartAsync(Good);
        _folder.WriteRevision(43, 1, Good + wrong);
        _folder.Write("active", "43\n");

        var reason =
            $"Revision 43 has {count}, so this version cannot serve it. Do not restart the server: it would then serve no "
            + "layers.";
        Assert.Equal((ChangeOutcome.ActiveUnreadable, 1L, 43L, reason), await PlanAsync());

        _folder.WriteRevision(44, 1, Good);
        _folder.Write("active", "44\n");
        Assert.Equal((ChangeOutcome.NeedsRestart, 1L, 44L, null), await PlanAsync());
    }

    /// <summary>No layers are served, so a restart can take none away.</summary>
    [Fact]
    public async Task After_a_start_that_could_not_serve_it_nothing_is_said_about_a_restart()
    {
        await StartAsync(Good + "server: { titel: x }\n");

        Assert.Equal(
            (ChangeOutcome.ActiveUnreadable, null, 1L, "Revision 1 has 1 error, so this version cannot serve it."),
            await PlanAsync()
        );
    }
}
