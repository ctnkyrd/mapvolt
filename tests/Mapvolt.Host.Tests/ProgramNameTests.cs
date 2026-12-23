using System.Diagnostics;

namespace Mapvolt.Host.Tests;

/// <summary>A printed command is pasted into a shell, so a path in it must arrive there as it is.</summary>
public sealed class ProgramNameTests
{
    [Theory]
    [InlineData("")]
    [InlineData("my data")]
    [InlineData("$HOME/$(pwd)/`pwd`")]
    [InlineData("it's ''quoted''")]
    [InlineData("say \"so\"")]
    [InlineData(@"back\slash\")]
    [InlineData("a;b&c|d<e>f(g)")]
    [InlineData("*?[a-z]{a,b}")]
    [InlineData("~home")]
    [InlineData("#note ! ^")]
    [InlineData("tab\tand\nline")]
    [InlineData("/srv/şehir/١")]
    public async Task A_shell_reads_the_quoted_path_back(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        var start = new ProcessStartInfo("/bin/sh", ["-c", $"printf %s {ProgramName.Quoted(path)}"])
        {
            RedirectStandardOutput = true,
        };
        using var shell = Process.Start(start)!;

        var read = await shell.StandardOutput.ReadToEndAsync(ct);
        await shell.WaitForExitAsync(ct);

        Assert.Equal((0, path), (shell.ExitCode, read));
    }

    [Fact]
    public void A_path_that_no_shell_changes_stays_as_it_is()
    {
        const string Path = "/var/lib/Map-volt_1.0+a,b:c=d@e%";

        Assert.Equal(Path, ProgramName.Quoted(Path));
    }

    [Theory]
    [InlineData("/srv/şehir")]
    [InlineData("~")]
    public void Any_other_sign_is_quoted(string path) => Assert.Equal($"'{path}'", ProgramName.Quoted(path));

    [Fact]
    public void The_named_directory_is_quoted_behind_the_command() =>
        Assert.EndsWith(
            @"show 3 --data-dir 'it'\''s here'",
            new ProgramName("it's here").Of("show 3"),
            StringComparison.Ordinal
        );
}
