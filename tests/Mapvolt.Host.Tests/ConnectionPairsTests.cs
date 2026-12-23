using System.Text;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>The mask and the search for stored passwords have to find the password that the driver uses.</summary>
public sealed class ConnectionPairsTests
{
    [Theory]
    [InlineData("Host=db7;;Password=x1y2")]
    [InlineData(";Password=x1y2")]
    [InlineData(" ; ;Password=x1y2;;")]
    [InlineData("Host=db7;\n;\tPassword=x1y2")]
    [InlineData("Password=\t\"x1y2\"")]
    [InlineData("Password=\n'x1y2' ;Host=db7")]
    [InlineData("Host=db7;;PSW=x1y2")]
    [InlineData("Password=x1y2\0")] // a file can end like this
    [InlineData("Host=db7;Password=x1y2 \0\n")]
    public void The_password_is_found_in_unusual_texts(string text)
    {
        Assert.Equal("x1y2", new NpgsqlConnectionStringBuilder(text).Password);

        Assert.Contains("x1y2", Passwords(text));
        Assert.Equal("login with *** failed", new Secrets([text]).Clean("login with x1y2 failed"));
    }

    /// <summary>Texts of random parts. Those that the driver refuses never reach a connection.</summary>
    [Fact]
    public void Whatever_password_the_driver_reads_is_found()
    {
        string[] parts =
        [
            "Password",
            "password ",
            "PWD",
            "psw",
            "Host",
            "User Name",
            "Timeout",
            "=",
            "=",
            "=",
            "=",
            ";",
            ";",
            ";",
            " ",
            "\t",
            "\n",
            "\r",
            "\0",
            "'",
            "\"",
            "''",
            "\"\"",
            "x1",
            "y2",
            "7",
        ];
        var random = new Random(2312);
        var read = 0;
        for (var i = 0; i < 300_000; i++)
        {
            var text = new StringBuilder(random.Next(2) == 0 ? "Password=" : "Host=db7;");
            for (var n = random.Next(1, 9); n > 0; n--)
            {
                text.Append(parts[random.Next(parts.Length)]);
            }
            string? password;
            try
            {
                password = new NpgsqlConnectionStringBuilder(text.ToString()).Password?.Trim();
            }
            catch (Exception error)
                when (error is ArgumentException or FormatException or OverflowException or KeyNotFoundException)
            {
                continue;
            }
            if (string.IsNullOrEmpty(password))
            {
                continue;
            }
            read++;
            Assert.True(
                Passwords(text.ToString()).Contains(password),
                $"The driver reads the password [{password}] in [{text}], seed 2312, text {i}."
            );
        }
        Assert.True(read > 10_000, $"Only {read} texts had a password.");
    }

    private static string[] Passwords(string text) =>
        [
            .. Secrets
                .Pairs(text)
                .Where(p => Secrets.Normalise(p.Key) is "password" or "pwd" or "psw")
                .Select(p => p.Value),
        ];
}
