using Mapvolt.Config;
using Mapvolt.Projection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Edges that review found in the first implementation: the order of the filters, the case of the prefix, the refusal
/// at start, the count at a stop, the reason of the failure line, health while starting, and new keys.
/// </summary>
public sealed class KeyEdgeTests
{
    // 43 characters of the alphabet of keys; "pw" at the third place.
    private const string Tail = "Qxpw7Rk2LmN9vB4cT6yH1jF8dS3aZ0eW5gU-iO_oPqE";
    private const string Key = "mvk1_" + Tail;

    private static void HoldsNoPartOf(string line)
    {
        for (var i = 0; i + 6 <= Tail.Length; i++)
        {
            Assert.False(line.Contains(Tail.Substring(i, 6), StringComparison.Ordinal), $"Part of the key: {line}");
        }
    }

    [Fact]
    public void A_short_connection_value_inside_a_key_does_not_unmask_the_rest_of_the_key()
    {
        Assert.Equal(43, Tail.Length);
        var secrets = new Secrets(["Host=db.example.org;Username=mapper;Password=pw;Database=gisdata"]);
        var provider = new LineLoggerProvider(secrets, TextWriter.Null);

        HoldsNoPartOf(
            provider.Format(DateTimeOffset.UnixEpoch, LogLevel.Warning, "Mapvolt.Host.X", $"a {Key} b", null)
        );
        HoldsNoPartOf(
            provider.Format(
                DateTimeOffset.UnixEpoch,
                LogLevel.Error,
                "Microsoft.AspNetCore.X",
                "m",
                new IOException(Key)
            )
        );
    }

    /// <summary>The mask ignores the case of the prefix.</summary>
    [Theory]
    [InlineData("MVK1_")]
    [InlineData("Mvk1_")]
    [InlineData("mVk1_")]
    public void A_key_whose_prefix_is_in_another_letter_case_is_masked(string prefix)
    {
        var provider = new LineLoggerProvider(Secrets.None, TextWriter.Null);

        HoldsNoPartOf(
            provider.Format(DateTimeOffset.UnixEpoch, LogLevel.Warning, "Mapvolt.Host.X", $"a {prefix}{Tail} b", null)
        );
    }

    [Fact]
    public async Task The_errors_of_a_refused_start_on_the_error_stream_hold_no_key()
    {
        var rig = new LoopRig(LoopRig.MissesColumn);
        var errors = new StringWriter();
        var life = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        var loader = new SnapshotLoader(
            ConfigurationDocument.Parse(LoopRig.Document).Document!,
            $"/srv/{Key}/m.yaml",
            rig,
            new ClosedFormProjection(),
            new ServerState(),
            new Outcome(),
            Secrets.None,
            life,
            NullLogger<SnapshotLoader>.Instance,
            errors,
            SnapshotLoader.RetryEvery,
            rig.Clock
        );
        await loader.StartAsync(TestContext.Current.CancellationToken);
        life.NotifyStarted();
        await LoopRig.UntilAsync(() => life.ApplicationStopping.IsCancellationRequested, "the start is refused");
        await loader.StopAsync(TestContext.Current.CancellationToken);

        Assert.Contains("m.yaml", errors.ToString(), StringComparison.Ordinal);
        HoldsNoPartOf(errors.ToString());
    }

    /// <summary>
    /// No count is lost at a stop: the pending count is written once when the host stops, and its timer is disposed, so
    /// the clock writes nothing more.
    /// </summary>
    [Fact]
    public async Task Failures_counted_before_a_stop_are_written_once_when_the_server_stops()
    {
        var host = await StartAsync();
        host.Activate(host.Restricted());
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(401, (await host.GetAsync(WmsCapabilities, Bearer(host.UnknownKey))).Status);
        }
        var (logs, clock) = (host.Logs, host.Keys.Clock);
        await host.DisposeAsync();
        string[] Counts() =>
            [
                .. logs
                    .Lines.Select(l => l.Text)
                    .Where(t =>
                        t.StartsWith("access: ", StringComparison.Ordinal) && t.Contains("request(s) had no valid")
                    )
                    .Select(t => t[..t.IndexOf(" request(s)", StringComparison.Ordinal)]),
            ];

        Assert.Equal(["access: 5"], Counts());
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(["access: 5"], Counts());
    }

    /// <summary>The reason follows the count only when the file of keys is stale, not for every problem of it.</summary>
    [Fact]
    public async Task A_damaged_line_that_is_not_stale_adds_no_reason_to_the_failure_line()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        host.Keys.Applies(KeyRig.Content(host.PlanningKey.Line(), "{\"broken\""));
        Assert.NotNull(host.Keys.File.Problem);

        Assert.Equal(401, (await host.GetAsync(WmsCapabilities, Bearer(host.UnknownKey))).Status);
        for (var i = 0; i < 12; i++)
        {
            host.Keys.Applies(KeyRig.Content(host.PlanningKey.Line(), "{\"broken\""));
            host.Keys.Clock.Advance(TimeSpan.FromSeconds(5));
        }

        var line = Assert.Single(host.Logs.Lines, l =>
            l.Text.StartsWith("access: 1 request(s)", StringComparison.Ordinal)
        );
        Assert.Equal("access: 1 request(s) had no valid access key since the last line about them.", line.Text);
    }

    [Fact]
    public void Two_hundred_new_keys_are_distinct_canonical_and_their_bits_look_random()
    {
        var keys = Enumerable.Range(0, 200).Select(_ => AccessKey.New()).ToArray();
        Assert.Equal(200, keys.Distinct(StringComparer.Ordinal).Count());
        var ones = 0;
        foreach (var key in keys)
        {
            var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(key.AsSpan(5));
            Assert.Equal(32, bytes.Length);
            Assert.Equal(key, "mvk1_" + System.Buffers.Text.Base64Url.EncodeToString(bytes));
            ones += bytes.Sum(b => System.Numerics.BitOperations.PopCount(b));
        }
        // 51,200 bits: the mean is 25,600, the standard deviation 113. Six deviations either way.
        Assert.InRange(ones, 25_600 - 680, 25_600 + 680);
    }

    /// <summary>
    /// While no snapshot is active, <c>/health/ready</c> says only the state when the host has a file of keys
    /// (<c>MAPVOLT_KEYS</c> set), and names the failed sources as today when it has none.
    /// </summary>
    [Theory]
    [InlineData(true, """{"status":"starting"}""")]
    [InlineData(false, """{"status":"starting","sources":["city"]}""")]
    public async Task While_starting_health_ready_names_no_source_when_there_is_a_file_of_keys(bool keys, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        using var rig = new KeyRig();
        var state = new ServerState();
        if (keys)
        {
            state.Keys = rig.File;
        }
        state.SourceFailed("city");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        Health.Map(app, state);
        await app.StartAsync(ct);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var answer = await client.GetAsync("/health/ready", ct);

            Assert.Equal((503, body), ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(ct)));
        }
        finally
        {
            await app.StopAsync(ct);
        }
    }
}
