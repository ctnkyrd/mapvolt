using System.Reflection;
using System.Text;
using Mapvolt.Config.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Cases found in review: a key valid before means valid at the time of the check, reads that flip between two
/// contents, a path that is no regular file, names of clients, a check that fails while it applies, and the memory
/// of a check of a file that did not change.
/// </summary>
public sealed class KeyFileHardeningTests : IDisposable
{
    private static readonly Random Seed = new(1216);
    private static readonly TestKey K = TestKey.Make(Seed);
    private static readonly TestKey L = TestKey.Make(Seed);

    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-keys-hard-").FullName;

    /// <summary>K and L valid, and the same file without K.</summary>
    private static readonly string A = KeyRig.Content(K.Line(), L.Line());
    private static readonly string B = KeyRig.Content(L.Line());

    // A key valid before means valid at the time of the check.

    [Fact]
    public void A_key_that_expired_and_returns_with_a_new_end_waits_while_a_line_is_damaged()
    {
        using var rig = new KeyRig();
        var before = KeyRig.Content(K.Line(more: ",\"expires\":\"2026-12-20\""), L.Line());
        rig.Applies(before);
        rig.Clock.Advance(new DateTimeOffset(2026, 12, 20, 23, 59, 58, TimeSpan.Zero) - rig.Clock.GetUtcNow());
        rig.Reads(before);
        rig.Clock.Advance(TimeSpan.FromSeconds(1.5)); // K expired at the end of 20 December
        Assert.Null(rig.File.ClientOf(K.Key));

        var after = KeyRig.Content(K.Line(more: ",\"expires\":\"2027-06-30\""), L.Line(), "{\"oops\"");
        rig.Reads(after, after);

        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.Null(rig.File.ClientOf(K.Key)); // not valid at the time of the check, so it waits
        Assert.NotNull(rig.File.Problem);
    }

    // Reads that flip between two contents.

    [Fact]
    public void Reads_that_flip_between_two_contents_apply_the_new_one_at_its_second_read()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(B, A);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        rig.Reads(B);

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
    }

    [Fact]
    public void Reads_that_keep_flipping_apply_each_content_in_turn()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(B, A, B);
        Assert.Null(rig.File.ClientOf(K.Key));
        rig.Reads(A, B, A);

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void Two_reads_of_the_applied_content_drop_the_new_one_and_a_single_read_of_it_later_does_not_apply()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(B, A, A);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        rig.Reads(B);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        rig.Reads(B);

        Assert.Null(rig.File.ClientOf(K.Key));
    }

    // A path that is no regular file.

    [Fact]
    public async Task A_named_pipe_is_unreadable_within_one_check_and_a_file_that_replaces_it_applies()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Named pipes as on Unix.");
        var pipe = KeyFileHostTests.Pipe(_folder);
        using var rig = new KeyRig(r => new KeyFile(pipe, KeyFileSystem.Instance, r.Clock, r.Logs));

        Assert.Equal(
            KeyFileFault.Unreadable,
            (await WithinOneCheckAsync(pipe, () => KeyFileSystem.Instance.Read(pipe))).Fault
        );
        for (var i = 0; i < 2; i++)
        {
            rig.Clock.Advance(await WithinOneCheckAsync(pipe, rig.File.Check));
        }
        Assert.NotNull(rig.File.Problem);
        Assert.Null(rig.File.ClientOf(K.Key));

        var file = Path.Combine(_folder, "keys.new");
        await File.WriteAllTextAsync(file, A, TestContext.Current.CancellationToken);
        File.Move(file, pipe, overwrite: true);
        rig.Clock.Advance(rig.File.Check());
        rig.Clock.Advance(rig.File.Check());

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);
    }

    /// <summary>A read or check must end before the next check is due. One that waits on the pipe is let go here.</summary>
    private static async Task<T> WithinOneCheckAsync<T>(string pipe, Func<T> work)
    {
        var task = Task.Run(work);
        try
        {
            return await task.WaitAsync(KeyFile.CheckEvery, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            KeyFileHostTests.Release(pipe);
            await task;
            throw new Xunit.Sdk.XunitException($"A read of the named pipe did not end within {KeyFile.CheckEvery}.");
        }
    }

    // Names of clients follow the rule of names of layers.

    [Theory]
    [InlineData("plan ning")]
    [InlineData("9lives")]
    [InlineData("-planning")]
    [InlineData("planlama-İzmir")]
    [InlineData("café")]
    [InlineData("a.b")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    public void A_client_name_outside_the_rule_of_names_damages_its_line(string client)
    {
        using var rig = new KeyRig();

        rig.Applies(KeyRig.Content(K.Line(client: client), L.Line()));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("_portal")]
    [InlineData("a-b_c")]
    [InlineData("Planning2")]
    public void A_client_name_inside_the_rule_of_names_is_valid(string client)
    {
        using var rig = new KeyRig();

        rig.Applies(KeyRig.Content(K.Line(client: client), L.Line()));

        Assert.Equal(client, rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);
    }

    // A check that fails while it applies.

    /// <summary>
    /// The seam that this test asks for: a constructor that also takes the judgement, by default
    /// <c>KeyJudgement.Of</c>. It is found by reflection so that the tests build before it exists.
    /// </summary>
    private static KeyFile WithJudge(
        KeyRig rig,
        Func<KeyLines, long, HashSet<string>, KeyJudgement?, KeyJudgement> judge
    )
    {
        Type[] parameters =
        [
            typeof(string),
            typeof(IKeyFileSystem),
            typeof(TimeProvider),
            typeof(ILogger),
            judge.GetType(),
        ];
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var constructor = typeof(KeyFile).GetConstructor(Any, parameters);
        Assert.True(
            constructor is not null,
            "KeyFile needs the constructor (string path, IKeyFileSystem files, TimeProvider clock, ILogger logger, "
                + "Func<KeyLines, long, HashSet<string>, KeyJudgement?, KeyJudgement>? judge = null)."
        );
        return (KeyFile)constructor.Invoke([KeyRig.Path, rig.Files, rig.Clock, rig.Logs, judge]);
    }

    [Fact]
    public void A_check_that_fails_while_it_applies_never_keeps_the_old_keys_beyond_the_stale_limit()
    {
        var failing = false;
        using var rig = new KeyRig(r =>
            WithJudge(r, (lines, now, remembered, before) =>
                failing
                    ? throw new InvalidOperationException("Planted fault.")
                    : KeyJudgement.Of(lines, now, remembered, before)
            )
        );
        rig.Applies(A);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));

        failing = true;
        var started = rig.Clock.GetTimestamp();
        while (rig.Clock.GetElapsedTime(started) <= KeyFile.StaleAfter)
        {
            rig.Reads(B);
        }

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);

        failing = false;
        rig.Reads(B, B);

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.Null(rig.File.Problem);
    }

    // Specification, section 8: large buffers are native; the managed heap holds only small objects.

    [Fact]
    public void A_check_of_a_file_that_did_not_change_allocates_less_than_the_large_object_threshold()
    {
        const long LargeObject = 85_000;
        var path = Path.Combine(_folder, "keys");
        var random = new Random(85);
        var text = new StringBuilder(KeyRig.Format);
        var keys = new List<TestKey>();
        while (true)
        {
            var key = TestKey.Make(random);
            var line = key.Line() + "\n";
            if (text.Length + line.Length > KeyFile.LargestBytes)
            {
                break;
            }
            text.Append(line);
            keys.Add(key);
        }
        File.WriteAllText(path, text.ToString());
        Assert.True(new FileInfo(path).Length > LargeObject);
        using var rig = new KeyRig(r => new KeyFile(path, KeyFileSystem.Instance, r.Clock, NullLogger.Instance));
        for (var i = 0; i < 3; i++) // two equal reads apply, and one more runs every path of an unchanged check once
        {
            rig.Clock.Advance(rig.File.Check());
        }
        Assert.Equal("planning", rig.File.ClientOf(keys[^1].Key));

        var before = GC.GetAllocatedBytesForCurrentThread();
        rig.File.Check();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(
            allocated < LargeObject,
            $"One check of an unchanged file of {text.Length} bytes allocated {allocated} bytes."
        );
    }

    // The start, with a read of the file of keys that has no result yet. A named pipe can no longer make one hang.

    private static async Task<LoopRig> WaitingForKeysAsync()
    {
        var rig = new LoopRig(LoopRig.Fits, keys: new ScriptedFiles());
        await rig.StartAsync();
        await LoopRig.UntilAsync(
            () => rig.Asked == 3 && rig.Clock.Waits.Contains(KeyFile.FirstResultLimit),
            "the compile is done and the start waits for the keys"
        );
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(rig.State.IsReady);
        return rig;
    }

    [Fact]
    public async Task The_first_snapshot_waits_for_the_first_result_and_comes_right_after_it()
    {
        var rig = await WaitingForKeysAsync();

        rig.Keys!.Check();
        rig.Keys.Check();
        await LoopRig.UntilAsync(() => rig.State.IsReady, "ready");

        Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(rig.Clock.GetTimestamp()));
        await rig.StopWithinASecondAsync();
    }

    [Fact]
    public async Task Without_a_result_the_first_snapshot_waits_10_s()
    {
        var rig = await WaitingForKeysAsync();

        rig.Clock.Advance(KeyFile.FirstResultLimit - TimeSpan.FromTicks(1));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(rig.State.IsReady);
        rig.Clock.Advance(TimeSpan.FromTicks(1));

        await LoopRig.UntilAsync(() => rig.State.IsReady, "ready");
        await rig.StopWithinASecondAsync();
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
