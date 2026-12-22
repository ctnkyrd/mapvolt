using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mapvolt.Config;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The built program <c>mapvolt init</c>, started by a shell that lets everybody read new files, with a locale that is
/// not UTF-8 and with variables of <c>serve</c> that would stop it.
/// </summary>
internal static class InitProgram
{
    public const string Reference = "env:CITY_DB";

    /// <param name="Code">The exit code, or 128 and the number of the signal that ended it.</param>
    /// <param name="Draft">The bytes on standard output.</param>
    /// <param name="Error">The error stream.</param>
    public sealed record Run(int Code, byte[] Draft, string Error)
    {
        public string[] Lines => Error.TrimEnd('\n').Split('\n');
    }

    public static Process Start(string? connection, string shell, params string[] args)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList =
            {
                "-c",
                shell + "umask 0; exec \"$0\" \"$@\"",
                Path.Combine(AppContext.BaseDirectory, "mapvolt"),
            },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment.Remove("CITY_DB");
        if (connection is not null)
        {
            start.Environment["CITY_DB"] = connection;
        }
        start.Environment["LC_ALL"] = "en_US.ISO-8859-1";
        start.Environment[CommandLine.ConfigVariable] = "/nowhere/mapvolt.yaml";
        start.Environment[CommandLine.ListenVariable] = "no address";
        return Process.Start(start)!;
    }

    /// <param name="process">From <see cref="Start"/>.</param>
    /// <param name="read">False: nobody reads its standard output, as behind a pipe whose reader has ended.</param>
    public static async Task<Run> EndAsync(Process process, bool read = true)
    {
        var ct = TestContext.Current.CancellationToken;
        using var draft = new MemoryStream();
        var output = process.StandardOutput.BaseStream;
        if (!read)
        {
            output.Close();
            output = Stream.Null;
        }
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await output.CopyToAsync(draft, ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        return new Run(process.ExitCode, draft.ToArray(), await error);
    }

    public static async Task<Run> RunAsync(string? connection, params string[] args)
    {
        using var process = Start(connection, "", args);
        return await EndAsync(process);
    }
}

/// <summary>Runs of <c>init</c> that end without a draft. No password, user or name of a database is told.</summary>
[Trait("Package", "Draft")]
public sealed class InitProgramTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-init-program-").FullName;

    private string Output => Path.Combine(_folder, "draft.yaml");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Exit code 1, no byte on standard output, no file, and these lines.</summary>
    private async Task EndsAsync(string? connection, string source, params string[] lines)
    {
        var run = await InitProgram.RunAsync(connection, "init", "--source", source, "--output", Output);

        Assert.Equal(lines, run.Lines);
        Assert.Equal((1, 0), (run.Code, run.Draft.Length));
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task A_reference_without_a_connection_behind_it()
    {
        const string NoValue =
            "mapvolt: env:CITY_DB has no value. Set it first, with the quotes: export CITY_DB=\"Host=...;Port=5432;"
            + "Database=...;Username=...;Password=...\"";
        await EndsAsync(null, "env:CITY_DB", NoValue);
        await EndsAsync("", "env:CITY_DB", NoValue);
        await EndsAsync(" ", "env:CITY_DB", NoValue);

        var large = Path.Combine(_folder, "large");
        await File.WriteAllTextAsync(
            large,
            new string(' ', 65 * 1024) + "Host=a",
            TestContext.Current.CancellationToken
        );
        foreach (var file in new[] { large, _folder, Path.Combine(_folder, "missing") })
        {
            const string NoFile =
                "cannot be used. The file must exist, hold the connection text, have at most 64 KB, and be readable for this user.";
            await EndsAsync(null, $"file:{file}", $"mapvolt: file:{file} {NoFile}");
        }

        const string NoConnection =
            "mapvolt: The value of env:CITY_DB is not a connection. It is not shown, because it may hold a password. Write "
            + "Host=...;Port=5432;Database=...;Username=...;Password=... A text that starts with postgresql:// is not supported.";
        await EndsAsync("postgresql://hidden:hunter2@db.hidden.example/city", "env:CITY_DB", NoConnection);
        await EndsAsync("Host=db.hidden.example;Passwort=hunter2", "env:CITY_DB", NoConnection);
    }

    [Fact]
    public async Task Nobody_answers()
    {
        var run = await InitProgram.RunAsync(
            "Host=127.0.0.1;Port=1;Username=hidden;Password=hunter2;Database=secret",
            "init",
            "--source",
            "env:CITY_DB"
        );

        Assert.Equal((1, 0, 2), (run.Code, run.Draft.Length, run.Lines.Length));
        Assert.Equal(
            "mapvolt: No connection to the database. Check Host and Port in env:CITY_DB, and that PostgreSQL runs there. In a container, localhost is the container itself.",
            run.Lines[0]
        );
        Assert.StartsWith("The driver says: ", run.Lines[1], StringComparison.Ordinal);
        Assert.DoesNotMatch("hidden|hunter2|secret", run.Error);
    }

    /// <summary>
    /// The user gives up while the database is silent. A program that a shell started in the background ignores Ctrl+C,
    /// and so do its children. Then the signal of a service manager takes its place.
    /// </summary>
    [Fact]
    public async Task Ctrl_C_ends_it_and_leaves_no_file()
    {
        var ct = TestContext.Current.CancellationToken;
        using var test = Process.Start(
            new ProcessStartInfo("/bin/sh", ["-c", "kill -INT $$; echo ignored"]) { RedirectStandardOutput = true }
        )!;
        var signal = await test.StandardOutput.ReadToEndAsync(ct) == "" ? "-INT" : "-TERM";
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        using var process = InitProgram.Start(
            $"Host=127.0.0.1;Port={port};Password=hunter2;Username=a;Database=b",
            "",
            "init",
            "--source",
            "env:CITY_DB",
            "--output",
            Output
        );
        var ending = InitProgram.EndAsync(process);
        using var connected = await silent.AcceptTcpClientAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);

        using var kill = Process.Start("kill", [signal, process.Id.ToString(CultureInfo.InvariantCulture)]);
        var run = await ending;

        Assert.NotEqual(0, run.Code);
        Assert.Empty(run.Draft);
        Assert.False(File.Exists(Output));
        Assert.DoesNotContain("Wrote", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_database_refuses_the_user_or_the_user_is_too_powerful()
    {
        var own = TestDatabase.ConnectionString();
        string With(string user, string? database = null)
        {
            var text = new NpgsqlConnectionStringBuilder(own) { Username = user, Password = "hunter2" };
            text.Database = database ?? text.Database;
            return text.ConnectionString;
        }
        var powerful = new NpgsqlConnectionStringBuilder(own).Username!;

        const string Login =
            "mapvolt: The database refused the login of env:CITY_DB. Check Username and Password, and that this machine may connect (pg_hba.conf).";
        await EndsAsync(
            With("mapvolt_nobody"),
            "env:CITY_DB",
            Login,
            "The driver says: 28000: role \"***\" does not exist"
        );
        await EndsAsync(
            With(powerful, "mapvolt_nowhere"),
            "env:CITY_DB",
            "mapvolt: PostgreSQL has no database with the name given in env:CITY_DB. Check Database=; capital letters count.",
            "The driver says: 3D000: database \"***\" does not exist"
        );

        // Also for a schema that does not exist: nobody repairs the name first and is refused then.
        var run = await InitProgram.RunAsync(
            With(powerful),
            "init",
            "--source",
            "env:CITY_DB",
            "--schema",
            "init_nowhere",
            "--output",
            Output
        );
        Assert.Equal((1, 0, 11), (run.Code, run.Draft.Length, run.Lines.Length));
        Assert.Equal(
            "mapvolt: The user of env:CITY_DB has too many rights for init, so no table was read and nothing was written.",
            run.Lines[0]
        );
        Assert.False(File.Exists(Output));
    }
}
