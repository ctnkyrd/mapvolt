using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>A server gets new connections while it runs. Their values are hidden before the first line can show them.</summary>
public sealed class SecretsOfConnectionsTests
{
    private static string Text(string user, string password) =>
        $"Host=db.example.internal;Database=citydb;Username={user};Password={password}";

    [Fact]
    public void A_value_that_is_added_is_hidden_from_the_next_line_on_and_nothing_is_forgotten()
    {
        var secrets = new Secrets([Text("first", "pw-7q")]);
        var output = new StringWriter();
        using var provider = new LineLoggerProvider(secrets, output);
        var log = provider.CreateLogger("Mapvolt.Host.X");
        const string Line = "first with pw-7q, second with pw-7q-new;x";

        log.LogWarning(Line);
        secrets.Add("Username=second;Password='pw-7q-new;x'");
        secrets.Add("");
        log.LogWarning(new IOException(Line), Line);

        var lines = output.ToString().Split('\n');
        Assert.EndsWith("*** with ***, second with ***-new;x", lines[0].TrimEnd(), StringComparison.Ordinal);
        // The longer value as a whole, although it holds a shorter one that is older.
        const string Hidden = "*** with ***, *** with ***";
        Assert.EndsWith($": {Hidden} | IOException: {Hidden}", lines[1].TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Values_are_added_while_other_threads_write()
    {
        const int Writers = 4,
            Each = 500;
        var secrets = new Secrets([]);
        var formatter = new LineLoggerProvider(secrets, TextWriter.Null);
        var known = new string[Writers * Each];
        var count = 0;
        var over = false;
        var readers = Enumerable
            .Range(0, 4)
            .Select(seed =>
                Task.Factory.StartNew(
                    () =>
                    {
                        var random = new Random(seed);
                        while (!Volatile.Read(ref over))
                        {
                            var filled = Volatile.Read(ref count);
                            if (filled > 0 && Volatile.Read(ref known[random.Next(filled)]) is { } value)
                            {
                                var line = formatter.Format(
                                    default,
                                    LogLevel.Error,
                                    "X",
                                    value,
                                    new IOException(value)
                                );
                                Assert.EndsWith("X: *** | IOException: ***", line, StringComparison.Ordinal);
                            }
                        }
                    },
                    TaskCreationOptions.LongRunning
                )
            )
            .ToArray();

        await Task.WhenAll(
            Enumerable
                .Range(0, Writers)
                .Select(writer =>
                    Task.Run(() =>
                    {
                        for (var i = 0; i < Each; i++)
                        {
                            var value = $"<{writer}/{i}>";
                            secrets.Add($"Password={value}");
                            Volatile.Write(ref known[Interlocked.Increment(ref count) - 1], value);
                        }
                    })
                )
        );
        Volatile.Write(ref over, true);

        await Task.WhenAll(readers);
        Assert.All(known, value => Assert.Equal("***", secrets.Clean(value)));
    }

    /// <summary>
    /// The file of a connection changes while the server starts. The text that is used must be one that the filter knows,
    /// so it may not come from another read. That these are the texts in use is checked where a second configuration is.
    /// </summary>
    [Fact]
    public async Task Every_text_of_a_connection_that_was_read_is_hidden()
    {
        using var file = new ChangingFile(number => Text($"user-of-{number}", $"pw-of-{number}"));
        var folder = Directory.CreateTempSubdirectory("mapvolt-secrets-").FullName;
        try
        {
            var document = Path.Combine(folder, "mapvolt.yaml");
            await File.WriteAllTextAsync(
                document,
                $"version: 1\nsources: {{ {file.Sources(50)} }}\n",
                TestContext.Current.CancellationToken
            );
            var seen = new HashSet<string>();
            for (var end = DateTime.UtcNow.AddSeconds(30); seen.Count < ChangingFile.Enough; )
            {
                Assert.True(DateTime.UtcNow < end, "The file did not change while it was read.");
                await using var app = MapvoltHost.Build(["serve", "--listen", "127.0.0.1:0", "--config", document]);
                var secrets = app.Services.GetRequiredService<Secrets>();
                var used = app.Services.GetRequiredService<LiveConfigurations>().Active.Connections;

                Assert.Equal(50, used.Count);
                foreach (var text in used.Values)
                {
                    var number = text[(text.LastIndexOf('-') + 1)..];
                    Assert.Equal(Text($"user-of-{number}", $"pw-of-{number}"), text);
                    Assert.Equal("*** and ***", secrets.Clean($"user-of-{number} and pw-of-{number}"));
                    seen.Add(number);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
