using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

public sealed class SecretsTests
{
    private const string Connection =
        "Host=db.internal.example;Port=5432;Database=citydb;Username=mapuser;Password=p4ss;w0rd";

    [Theory]
    [InlineData("db.internal.example")]
    [InlineData("citydb")]
    [InlineData("mapuser")]
    [InlineData("p4ss")]
    public void Every_private_value_of_the_connection_is_removed(string value)
    {
        var secrets = new Secrets([Connection]);

        var text = secrets.Clean($"failed for {value} at {value}");

        Assert.DoesNotContain(value, text, StringComparison.Ordinal);
        Assert.Equal("failed for *** at ***", text);
    }

    [Fact]
    public void The_whole_connection_text_is_removed_first()
    {
        var text = new Secrets([Connection]).Clean($"bad connection string: {Connection}");

        Assert.Equal("bad connection string: ***", text);
    }

    [Fact]
    public void Values_that_are_not_private_stay()
    {
        var text = new Secrets([Connection]).Clean("port 5432, pool of 8, Port, Database");

        Assert.Equal("port 5432, pool of 8, Port, Database", text);
    }

    [Theory]
    [InlineData("Host=\"a;b\";Password='it''s;here'", "a;b")]
    [InlineData("Host=\"a;b\";Password='it''s;here'", "it's;here")]
    [InlineData("SERVER = one, two ; User Id = bob", "one")]
    [InlineData("SERVER = one, two ; User Id = bob", "two")]
    [InlineData("SERVER = one, two ; User Id = bob", "bob")]
    [InlineData("Ssl_Password=klm;Client Certificate=/etc/tls/c.pem", "klm")]
    [InlineData("Ssl_Password=klm;Client Certificate=/etc/tls/c.pem", "/etc/tls/c.pem")]
    public void Quotes_lists_spaces_and_other_spellings_of_the_keys_are_understood(string connection, string value)
    {
        Assert.DoesNotContain(value, new Secrets([connection]).Clean($"x {value} y"), StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_to_hide_changes_nothing()
    {
        Assert.Equal("a;b=c", Secrets.None.Clean("a;b=c"));
        Assert.Equal("a;b=c", new Secrets(["", "  "]).Clean("a;b=c"));
    }

    [Fact]
    public void A_log_line_has_the_time_the_level_and_the_category_and_is_one_line()
    {
        var provider = new LineLoggerProvider(new Secrets([Connection]), TextWriter.Null);
        var error = new InvalidOperationException(
            "outer says mapuser\nsecond line",
            new AggregateException(new IOException("inner says p4ss"), new Exception("again db.internal.example"))
        );

        var line = provider.Format(DateTimeOffset.UnixEpoch, LogLevel.Warning, "Mapvolt.Host.Thing", "message", error);

        Assert.StartsWith(
            "1970-01-01T00:00:00.000Z warn  Host.Thing: message | InvalidOperationException: ",
            line,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain('\n', line);
        Assert.Contains("outer says ***", line, StringComparison.Ordinal);
        Assert.Contains("IOException: inner says ***", line, StringComparison.Ordinal);
        Assert.Contains("again ***", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_addresses_that_a_driver_adds_to_its_messages_are_masked_in_exceptions_only()
    {
        var provider = new LineLoggerProvider(Secrets.None, TextWriter.Null);

        var line = provider.Format(
            DateTimeOffset.UnixEpoch,
            LogLevel.Information,
            "X",
            "listening on http://127.0.0.1:8080",
            new IOException("Failed to connect to 10.20.30.40:5432 and [::1]:5432 and fe80:0:0:0:1:2:3:4")
        );

        Assert.Contains("listening on http://127.0.0.1:8080", line, StringComparison.Ordinal);
        Assert.Contains("Failed to connect to [address] and [::1]:5432 and [address]", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_very_deep_chain_is_cut_and_never_loops()
    {
        Exception error = new InvalidOperationException("bottom");
        for (var i = 0; i < 1000; i++)
        {
            error = new InvalidOperationException($"level {i}", error);
        }

        var line = new LineLoggerProvider(Secrets.None, TextWriter.Null).Format(
            DateTimeOffset.UnixEpoch,
            LogLevel.Error,
            "X",
            "m",
            error
        );

        Assert.Contains("level 999", line, StringComparison.Ordinal);
        Assert.DoesNotContain("bottom", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_logger_writes_the_line_to_the_output()
    {
        var output = new StringWriter();
        using var provider = new LineLoggerProvider(new Secrets([Connection]), output);

        provider
            .CreateLogger("Mapvolt.Protocols.X")
            .LogError(new InvalidOperationException("mapuser"), "failed for citydb");

        var line = output.ToString();
        Assert.EndsWith(Environment.NewLine, line, StringComparison.Ordinal);
        Assert.Contains(
            "error Protocols.X: failed for *** | InvalidOperationException: ***",
            line,
            StringComparison.Ordinal
        );
    }

    private const string Local = "Host=127.0.0.1;Port=5432;Database=citydb;Username=mapuser;Password=pw-7q";

    [Fact]
    public void With_the_database_on_this_machine_the_address_of_our_own_line_stays_readable()
    {
        var output = new StringWriter();
        using var provider = new LineLoggerProvider(new Secrets([Local]), output);

        provider.CreateLogger("Mapvolt.Host.Listening").LogInformation("Now listening on: http://127.0.0.1:18080");

        Assert.Contains("Now listening on: http://127.0.0.1:18080", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    public void A_loopback_host_is_no_secret_but_the_rest_of_the_connection_is(string host)
    {
        var secrets = new Secrets([$"Host={host};Database=citydb;Username=mapuser;Password=pw-7q"]);

        Assert.Equal($"to {host} as *** with ***", secrets.Clean($"to {host} as mapuser with pw-7q"));
    }

    [Fact]
    public void A_loopback_name_in_an_exception_is_readable_and_another_address_is_masked()
    {
        var provider = new LineLoggerProvider(new Secrets([Local]), TextWriter.Null);

        var line = provider.Format(
            DateTimeOffset.UnixEpoch,
            LogLevel.Warning,
            "Mapvolt.Protocols.X",
            "failed",
            new IOException("Failed to connect to 127.0.0.1:5432 and [::1]:5432 and 10.1.2.3:5432")
        );

        Assert.Contains(
            "Failed to connect to 127.0.0.1:5432 and [::1]:5432 and [address]",
            line,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_host_that_is_not_a_loopback_stays_hidden_also_inside_a_longer_text()
    {
        var secrets = new Secrets(["Host=db.example.internal;Username=mapuser;Password=pw-7q"]);

        var text = secrets.Clean(
            "no route to db.example.internal:5432, ssl://db.example.internal/x, db.example.internal.corp"
        );

        Assert.DoesNotContain("db.example.internal", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    public void A_password_is_hidden_in_every_case_also_when_it_looks_like_a_loopback_name(string password)
    {
        var secrets = new Secrets([$"Host=localhost;Username=mapuser;Password={password}"]);
        var output = new StringWriter();
        using var provider = new LineLoggerProvider(secrets, output);

        provider
            .CreateLogger("Mapvolt.Protocols.X")
            .LogError(new IOException($"bad password {password}"), "password was {Password}", password);

        Assert.DoesNotContain(password, output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("password pw-7q")]
    [InlineData("user mapuser")]
    [InlineData("host db.example.internal")]
    [InlineData("database citydb")]
    public void A_message_under_Mapvolt_Host_is_cleaned_like_any_other(string text)
    {
        var secrets = new Secrets(["Host=db.example.internal;Database=citydb;Username=mapuser;Password=pw-7q"]);
        var provider = new LineLoggerProvider(secrets, TextWriter.Null);

        var line = provider.Format(DateTimeOffset.UnixEpoch, LogLevel.Warning, "Mapvolt.Host.X", text, null);

        Assert.EndsWith("***", line, StringComparison.Ordinal);
        Assert.DoesNotContain("pw-7q", line, StringComparison.Ordinal);
        Assert.DoesNotContain("mapuser", line, StringComparison.Ordinal);
        Assert.DoesNotContain("db.example.internal", line, StringComparison.Ordinal);
        Assert.DoesNotContain("citydb", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_listening_line_stays_readable_also_when_the_database_is_on_the_same_non_loopback_address()
    {
        var output = new StringWriter();
        using var provider = new LineLoggerProvider(
            new Secrets(["Host=10.1.2.3;Database=citydb;Username=mapuser;Password=pw-7q"]),
            output
        );

        provider.CreateLogger("Mapvolt.Host.Listening").LogInformation("Now listening on: http://10.1.2.3:8080");

        Assert.Contains("Now listening on: http://10.1.2.3:8080", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_framework_line_about_the_addresses_is_dropped_and_its_other_lines_stay()
    {
        var output = new StringWriter();
        using var provider = new LineLoggerProvider(new Secrets([Local]), output);
        var logger = provider.CreateLogger("Microsoft.Hosting.Lifetime");

        logger.LogInformation("Now listening on: http://127.0.0.1:1");
        logger.LogInformation("Application started. Press Ctrl+C to shut down.");

        Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Application started", output.ToString(), StringComparison.Ordinal);
    }
}
