using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// <c>mapvolt key new &lt;client&gt;</c>, run as the built program: it prints a new key once and the line for the file of
/// keys, and writes nothing. The key is <c>mvk1_</c> and 43 characters of base64url for 32 random bytes; the line is
/// read back by the file of keys as a valid key of that client. A client name outside the rule of names, a reserved
/// one, and one that starts like a key are refused as wrong use, and a refusal never quotes the name.
/// </summary>
public sealed partial class KeyNewTests : IDisposable
{
    private const string Rule = "[A-Za-z_][A-Za-z0-9_-]*";

    /// <summary>Wrong use of any command, section 1.4 of the specification.</summary>
    private const int WrongUse = 64;

    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-key-new-").FullName;

    [GeneratedRegex("mvk1_[A-Za-z0-9_-]+")]
    private static partial Regex KeyLike();

    private sealed record Run(int Code, string Output, string Error)
    {
        public override string ToString() => $"exit {Code}\nstandard output:\n{Output}\nerror stream:\n{Error}";
    }

    /// <summary>
    /// Runs the program in a folder of its own, with a file of keys in it named by <c>MAPVOLT_KEYS</c>, and checks that
    /// the folder and that file are as before.
    /// </summary>
    private async Task<Run> RunAsync(params string[] args)
    {
        var ct = TestContext.Current.CancellationToken;
        var keys = Path.Combine(_folder, "keys");
        await File.WriteAllTextAsync(keys, KeyRig.Content(), ct);
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mapvolt"))
        {
            WorkingDirectory = _folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment[KeyFile.Variable] = keys;
        start.Environment.Remove(CommandLine.ConfigVariable);
        start.Environment.Remove(CommandLine.ListenVariable);

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"mapvolt {string.Join(' ', args)} did not end in 30 s.");
        }
        var run = new Run(process.ExitCode, await output, await error);

        Assert.Equal(["keys"], Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName));
        Assert.Equal(KeyRig.Content(), await File.ReadAllTextAsync(keys, ct));
        return run;
    }

    /// <summary>The key and the line of a run that worked.</summary>
    private static (string Key, string Line) Made(Run run)
    {
        Assert.True(run.Code == 0, run.ToString());
        var keys = KeyLike().Matches(run.Output + run.Error).Select(m => m.Value).ToArray();
        Assert.True(keys.Length == 1, $"The key must be printed once. {run}");
        Assert.DoesNotMatch(KeyLike(), run.Error);
        string[] lines =
        [
            .. run.Output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('{') && l.EndsWith('}')),
        ];
        Assert.True(lines.Length == 1, $"One line for the file must be printed. {run}");
        return (keys[0], lines[0]);
    }

    [Fact]
    public async Task It_prints_one_key_and_its_line_which_the_file_of_keys_reads_as_valid_for_the_client()
    {
        var (key, line) = Made(await RunAsync("key", "new", "planning"));

        Assert.Equal(48, key.Length);
        var random = Base64Url.DecodeFromChars(key.AsSpan(5));
        Assert.Equal(32, random.Length);
        Assert.Equal(key, "mvk1_" + Base64Url.EncodeToString(random));

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(key)));
        Assert.DoesNotContain(key, line, StringComparison.Ordinal);
        using (var json = JsonDocument.Parse(line))
        {
            Assert.Equal("planning", json.RootElement.GetProperty("client").GetString());
            Assert.Equal(hash, json.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(hash[..12], json.RootElement.GetProperty("id").GetString());
        }

        using var rig = new KeyRig();
        rig.Applies(KeyRig.Format + line + "\n");
        Assert.Equal("planning", rig.File.ClientOf(key));
        Assert.Null(rig.File.Problem);
    }

    [Fact]
    public async Task Each_run_gives_another_key()
    {
        string[] keys =
        [
            Made(await RunAsync("key", "new", "planning")).Key,
            Made(await RunAsync("key", "new", "planning")).Key,
            Made(await RunAsync("key", "new", "portal")).Key,
        ];

        Assert.Equal(3, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("_portal")]
    [InlineData("a-b_c")]
    [InlineData("Planning2")]
    [InlineData("x")]
    public async Task A_name_inside_the_rule_gives_a_key_of_that_client(string client)
    {
        var (key, line) = Made(await RunAsync("key", "new", client));

        using var rig = new KeyRig();
        rig.Applies(KeyRig.Format + line + "\n");
        Assert.Equal(client, rig.File.ClientOf(key));
    }

    /// <summary>The rule sets no length. Whatever the program accepts, the file of keys must accept as well.</summary>
    [Theory]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(300)]
    public async Task A_long_name_is_refused_or_its_line_is_valid(int length)
    {
        var client = new string('a', length);
        var run = await RunAsync("key", "new", client);

        if (run.Code == 0)
        {
            var (key, line) = Made(run);
            using var rig = new KeyRig();
            rig.Applies(KeyRig.Format + line + "\n");
            Assert.True(rig.File.ClientOf(key) == client, $"The file of keys refuses the line of {length} characters.");
        }
        else
        {
            Refused(run, client);
        }
    }

    /// <summary>The run ends with 64, the code of wrong use, prints no key and does not quote the refused name.</summary>
    private static void Refused(Run run, string client)
    {
        Assert.True(run.Code == WrongUse, run.ToString());
        Assert.DoesNotMatch(KeyLike(), run.Output + run.Error);
        Assert.DoesNotContain("is not known", run.Error, StringComparison.Ordinal);
        Assert.NotEqual("", run.Error.Trim());
        // The argument as typed. The word public is ours, so a refusal may say that it is reserved.
        if (client.Length > 0 && client != "public")
        {
            Assert.DoesNotContain(client, run.Output + run.Error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("1planning")]
    [InlineData("-planning")]
    [InlineData("plan ning")]
    [InlineData("plan.ning")]
    [InlineData("plan/ning")]
    [InlineData("İlçe")]
    [InlineData("ğöl")]
    [InlineData("planning\"")]
    public async Task A_name_that_breaks_the_rule_is_refused_with_the_rule_and_no_key(string client)
    {
        var run = await RunAsync("key", "new", client);

        Refused(run, client);
        Assert.Contains(Rule, run.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>public</c> in any letter case is reserved for everyone. A name that starts with <c>mvk1_</c> in any letter case
    /// is refused before the rule of names, so a key pasted in place of the name is never repeated.
    /// </summary>
    [Theory]
    [InlineData("public")]
    [InlineData("Public")]
    [InlineData("PUBLIC")]
    [InlineData("PuBlIc")]
    [InlineData("{key}")]
    [InlineData("mvk1_")]
    [InlineData("mvk1_x")]
    [InlineData("MVK1_planning")]
    [InlineData("Mvk1_{key43}")]
    public async Task A_reserved_name_or_a_name_that_starts_like_a_key_is_refused(string client)
    {
        var key = TestKey.Make(new Random(9301)).Key;
        client = client
            .Replace("{key43}", key[5..], StringComparison.Ordinal)
            .Replace("{key}", key, StringComparison.Ordinal);

        Refused(await RunAsync("key", "new", client), client);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("key", "new")]
    [InlineData("key", "new", "planning", "portal")]
    [InlineData("key", "old", "planning")]
    public async Task A_wrong_use_of_key_prints_no_key_and_shows_how_to_use_it(params string[] args)
    {
        var run = await RunAsync(args);

        Assert.True(run.Code == WrongUse, run.ToString());
        Assert.DoesNotMatch(KeyLike(), run.Output + run.Error);
        Assert.Contains("key new", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_help_names_the_command()
    {
        var run = await RunAsync("--help");

        Assert.Equal(0, run.Code);
        Assert.Contains("mapvolt key new <client>", run.Output, StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
