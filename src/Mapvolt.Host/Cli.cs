using System.Net.Sockets;
using Mapvolt.Sources.PostGis;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;

namespace Mapvolt.Host;

/// <summary>
/// The program: the commands and their exit codes. 0 done, 1 failed, 2 a plan with warnings or a draft without layers,
/// 64 wrong use.
/// </summary>
internal static class Cli
{
    /// <summary>EX_USAGE: a typo is not the "valid with warnings" of <c>plan</c>, which is 2.</summary>
    public const int WrongUse = 64;

    /// <param name="draft">Where <c>init</c> and <c>show</c> write a document. Null: standard output, as bytes.</param>
    /// <param name="input">Where <c>plan -</c> and <c>apply -</c> read their document. Null: standard input.</param>
    /// <param name="clock">For the time that a check or a change is waited for. Null: the clock of the system.</param>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        Stream? draft = null,
        Stream? input = null,
        TimeProvider? clock = null
    )
    {
        CommandLine line;
        try
        {
            line = CommandLine.Parse(args, Environment.GetEnvironmentVariable);
        }
        catch (ArgumentException wrong)
        {
            await error.WriteLineAsync(KeyMask.Of($"mapvolt: {wrong.Message}"));
            return WrongUse;
        }

        switch (line.Command)
        {
            case CommandKind.Help:
                await output.WriteLineAsync(CommandLine.Usage);
                return 0;
            case CommandKind.Version:
                await output.WriteLineAsync($"mapvolt {MapvoltHost.Version}");
                return 0;
            case CommandKind.Init:
                await using (var standard = StandardOutput())
                {
                    return await InitCommand.RunAsync(
                        line.Init!,
                        draft ?? standard,
                        error,
                        TimeProvider.System,
                        PostGisSurvey.RunAsync
                    );
                }
            case CommandKind.Plan or CommandKind.Apply or CommandKind.Rollback:
                await using (var standard = input is null && line.Document == "-" ? Console.OpenStandardInput() : null)
                {
                    return await new AdminClient(line, output, error, clock).RunAsync(input: input ?? standard);
                }
            case CommandKind.Status or CommandKind.History:
                return await new AdminClient(line, output, error).RunAsync();
            case CommandKind.Show:
                // A terminal gets the text through output, with signs that nobody sees made visible.
                await using (
                    var bytes = draft is null && !Console.IsOutputRedirected ? null : draft ?? StandardOutput()
                )
                {
                    return await new AdminClient(line, output, error).RunAsync(bytes);
                }
            case CommandKind.Health:
                return await HealthProbe.RunAsync(line, error);
            case CommandKind.KeyNew:
                await output.WriteAsync(KeyNew.Text(line.KeyClient!, DateTimeOffset.UtcNow));
                return 0;
            default:
                return await ServeAsync(args, error);
        }
    }

    private static async Task<int> ServeAsync(string[] args, TextWriter error)
    {
        WebApplication app;
        try
        {
            app = MapvoltHost.Build(args);
        }
        catch (StartupRefusedException refused)
        {
            foreach (var text in refused.Lines)
            {
                await error.WriteLineAsync(KeyMask.Of(text));
            }
            return 1;
        }

        // RunAsync disposes the services when it ends.
        var secrets = app.Services.GetRequiredService<Secrets>();
        var outcome = app.Services.GetRequiredService<Outcome>();
        await using (app)
        {
            try
            {
                await app.RunAsync();
            }
            catch (StartupRefusedException refused) // found only when the server started
            {
                foreach (var text in refused.Lines)
                {
                    await error.WriteLineAsync(KeyMask.Of($"mapvolt: {text}"));
                }
                return 1;
            }
            catch (OperationCanceledException)
            {
                // The shutdown time ran out while a request was still running. The server is stopped, as asked.
            }
            catch (Exception failure) when (failure is IOException or SocketException or InvalidOperationException)
            {
                // Mostly an address that is taken. Whatever the text holds went through the log filter before.
                await error.WriteLineAsync(
                    secrets.Clean(
                        KeyMask.Of(
                            $"mapvolt: the server cannot run: {failure.Message} Change --listen if the address is taken."
                        )
                    )
                );
                return 1;
            }
            return outcome.ExitCode;
        }
    }

    /// <summary>
    /// Standard output as bytes. The stream of the console drops the error of a closed pipe, so a pipe, a socket or a
    /// terminal is written to as a file. A file is not: <see cref="FileStream"/> keeps a position of its own there, so
    /// it would write over what <c>&gt;&gt;</c> keeps, and a later command would write over the draft.
    /// A descriptor that the caller made non-blocking fails here once its buffer is full, with a message.
    /// </summary>
    private static Stream StandardOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            var direct = new FileStream(new SafeFileHandle(1, ownsHandle: false), FileAccess.Write, bufferSize: 0);
            if (!direct.CanSeek)
            {
                return direct;
            }
        }

        return Console.OpenStandardOutput();
    }
}
