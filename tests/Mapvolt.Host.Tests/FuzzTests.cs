using System.Text;

namespace Mapvolt.Host.Tests;

/// <summary>Everything the host reads from outside: arguments, files and headers. A fixed seed, so a failure repeats.</summary>
public sealed class FuzzTests
{
    private const int Rounds = 5_000;

    private static string Noise(Random random, int length)
    {
        const string Alphabet = "abc-=:;,'\" \t\n\r/\\[]{}*0123456789%<>&.é€😀";
        var text = new StringBuilder();
        for (var i = 0; i < length; i++)
        {
            text.Append(Alphabet[random.Next(Alphabet.Length)]);
        }
        return text.ToString();
    }

    [Fact]
    public void Arguments_end_in_a_command_or_in_an_ArgumentException_and_nothing_else()
    {
        var random = new Random(4711);
        string[] pieces = ["serve", "health", "--config", "--listen", "--data-dir", "--help", "-h", "--listen=", "x:1"];
        for (var round = 0; round < Rounds; round++)
        {
            var args = Enumerable
                .Range(0, random.Next(0, 6))
                .Select(_ =>
                    random.Next(3) == 0 ? Noise(random, random.Next(0, 12)) : pieces[random.Next(pieces.Length)]
                )
                .ToArray();
            try
            {
                var line = CommandLine.Parse(args, _ => random.Next(2) == 0 ? Noise(random, 6) : null);
                if (line.Command == CommandKind.Serve)
                {
                    _ = line.ListenUrl;
                }
            }
            catch (ArgumentException)
            {
                // the allowed way to refuse
            }
        }
    }

    [Fact]
    public void Secrets_never_fail_on_any_connection_text_or_any_line()
    {
        var random = new Random(4712);
        for (var round = 0; round < Rounds; round++)
        {
            var secrets = new Secrets([
                Noise(random, random.Next(0, 40)),
                $"Host={Noise(random, 5)};Password={Noise(random, 5)}",
            ]);

            var line = Noise(random, random.Next(0, 80));

            Assert.NotNull(secrets.Clean(line));
        }
    }

    [Fact]
    public void A_logged_exception_is_always_one_line_without_its_secrets()
    {
        var random = new Random(4713);
        var provider = new LineLoggerProvider(new Secrets(["Host=hidden-host;Password=hidden-pw"]), TextWriter.Null);
        for (var round = 0; round < Rounds; round++)
        {
            var message = Noise(random, random.Next(0, 60)) + (random.Next(2) == 0 ? "hidden-host" : "hidden-pw");
            var error = new InvalidOperationException(
                message,
                new AggregateException(new IOException(Noise(random, 20), new Exception(message)))
            );

            var line = provider.Format(
                DateTimeOffset.UnixEpoch,
                Microsoft.Extensions.Logging.LogLevel.Error,
                "X",
                Noise(random, 10),
                error
            );

            Assert.DoesNotContain('\n', line);
            Assert.DoesNotContain('\r', line);
            Assert.DoesNotContain("hidden-host", line, StringComparison.Ordinal);
            Assert.DoesNotContain("hidden-pw", line, StringComparison.Ordinal);
        }
    }
}
