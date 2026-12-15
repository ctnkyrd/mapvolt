using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// Read by content every second, two equal reads, five reads that differ, the
/// memory of revoked hashes, 10 s without a check, and the first result. Scripted reads and a test clock.
/// </summary>
public sealed class KeyFileTimeTests
{
    private static readonly Random Seed = new(1214);
    private static readonly TestKey K = TestKey.Make(Seed);
    private static readonly TestKey L = TestKey.Make(Seed);

    private static readonly string A = KeyRig.Content(K.Line(), L.Line("portal"));
    private static readonly string KRevoked = KeyRig.Content(
        K.Line(more: ",\"revoked\":\"2026-12-20\""),
        L.Line("portal")
    );
    private static readonly KeyFileRead Missing = KeyFileRead.Failed(KeyFileFault.Missing);

    private static string Variant(int i) => KeyRig.Content(K.Line(), L.Line("portal", $",\"note\":\"{i}\""));

    [Fact]
    public void A_new_result_is_read_again_after_100_ms_and_then_every_second()
    {
        using var rig = new KeyRig();
        static TimeSpan ms(int value) => TimeSpan.FromMilliseconds(value);

        Assert.Equal([ms(100), ms(1000), ms(1000)], rig.Reads(A, A, A));
        Assert.Equal([ms(100), ms(1000), ms(1000)], rig.Reads(KRevoked, KRevoked, KRevoked));
        Assert.Equal([ms(100), ms(1000)], rig.Reads(Missing, Missing));
    }

    [Fact]
    public void Reads_A_B_B_give_B_and_nothing_applies_before()
    {
        using var rig = new KeyRig();
        var b = KeyRig.Content(L.Line("portal"));

        rig.Reads(A, b);
        Assert.False(rig.File.FirstResult.IsCompleted);
        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.ClientOf(L.Key));

        rig.Reads(b);
        Assert.True(rig.File.FirstResult.IsCompletedSuccessfully);
        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
    }

    [Fact]
    public void A_single_read_does_not_apply_and_a_mixed_read_never_enters_the_memory_of_revoked_hashes()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(KRevoked);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        rig.Reads(A, A, A);

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void Of_five_different_reads_the_fifth_applies_with_a_warning_and_is_not_remembered()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(Variant(1), Variant(2), Variant(3), Variant(4));
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);
        Assert.DoesNotContain(rig.Logs.Lines, l => l.Level >= LogLevel.Warning);

        rig.Reads(KRevoked);
        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
        Assert.Contains(rig.Logs.Lines, l => l.Level == LogLevel.Warning);

        rig.Reads(A, A);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);
    }

    [Fact]
    public void Five_different_reads_at_the_start_give_the_first_result()
    {
        using var rig = new KeyRig();

        rig.Reads(Variant(1), Variant(2), Variant(3), Variant(4));
        Assert.False(rig.File.FirstResult.IsCompleted);
        rig.Reads(A);

        Assert.True(rig.File.FirstResult.IsCompletedSuccessfully);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void A_hash_revoked_in_two_equal_reads_stays_invalid_whatever_later_reads_say()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(KRevoked, KRevoked);
        Assert.Null(rig.File.ClientOf(K.Key));

        rig.Applies(A); // the line without "revoked", as from an old copy
        Assert.Null(rig.File.ClientOf(K.Key));
        rig.Reads(Missing, Missing);
        rig.Applies(KeyRig.Content(L.Line("portal")));
        rig.Applies(A);
        rig.Clock.Advance(TimeSpan.FromDays(30));
        rig.Applies(A);

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
    }

    [Fact]
    public void A_file_that_goes_missing_takes_the_keys_only_after_two_equal_reads()
    {
        using var rig = new KeyRig();
        rig.Applies(A);

        rig.Reads(Missing);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        rig.Reads(Missing);
        Assert.Null(rig.File.ClientOf(K.Key));

        rig.Applies(A);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void After_10_s_without_a_check_no_key_is_valid_and_the_next_good_check_brings_them_back()
    {
        using var rig = new KeyRig();
        rig.Applies(A);
        rig.Reads(A); // the check has ended now; the clock stands 1 s later
        rig.Clock.Advance(TimeSpan.FromSeconds(8.9));
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);

        rig.Clock.Advance(TimeSpan.FromSeconds(0.1)); // exactly 10 s
        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);

        rig.File.Check();
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);
    }

    [Fact]
    public void No_key_is_valid_before_the_first_result_also_for_a_missing_file()
    {
        using var rig = new KeyRig();
        Assert.False(rig.File.FirstResult.IsCompleted);

        rig.Reads(Missing);
        Assert.False(rig.File.FirstResult.IsCompleted);
        rig.Reads(Missing);

        Assert.True(rig.File.FirstResult.IsCompletedSuccessfully);
        Assert.Null(rig.File.ClientOf(K.Key));
    }

    [Fact]
    public async Task A_hanging_read_gives_no_valid_key_after_10_s_and_lookups_never_wait_for_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rig = new KeyRig();
        rig.Files.Then(ScriptedFiles.Text(A));
        rig.File.Start();
        await Until(rig, () => rig.File.FirstResult.IsCompleted, ct);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));

        rig.Files.Gate = new SemaphoreSlim(0);
        await Until(rig, () => rig.Files.Hanging > 0, ct); // the next read hangs now
        var found = await Task.Run(() => rig.File.ClientOf(K.Key), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("planning", found);

        rig.Clock.Advance(KeyFile.StaleAfter);
        await Until(rig, () => rig.File.ClientOf(K.Key) is null, ct, move: false);
        Assert.NotNull(rig.File.Problem);

        rig.Files.Open();
        await Until(rig, () => rig.File.ClientOf(K.Key) is not null, ct);
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
    }

    /// <summary>Moves the clock in steps of 50 ms until the condition holds, for at most 5 s of real time.</summary>
    private static async Task Until(KeyRig rig, Func<bool> condition, CancellationToken ct, bool move = true)
    {
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "The condition did not hold within 5 s.");
            if (move)
            {
                rig.Clock.Advance(TimeSpan.FromMilliseconds(50));
            }
            await Task.Delay(1, ct);
        }
    }

    [Theory]
    [InlineData(
        "1100 1000 254:1 /docker/volumes/keys/_data/keys /etc/mapvolt/keys ro,relatime - ext4 /dev/vda1 rw",
        true
    )]
    [InlineData("1100 1000 254:1 /docker/volumes/conf/_data /etc/mapvolt ro,relatime - ext4 /dev/vda1 rw", false)]
    public void The_warning_for_a_file_mounted_alone_comes_with_the_first_result(string mount, bool warns)
    {
        using var rig = new KeyRig();
        rig.Files.Mounts = "1000 990 0:60 / / rw,relatime master:300 - overlay overlay rw\n" + mount + "\n";

        rig.Applies(A);

        Assert.Equal(
            warns,
            rig.Logs.Lines.Any(l =>
                l.Level == LogLevel.Warning && l.Text.Contains(KeyFile.MountedAloneWarning, StringComparison.Ordinal)
            )
        );
        Assert.Equal(
            "The file keys is mounted alone. A revocation may not arrive. Mount its folder, or restart after each change.",
            KeyFile.MountedAloneWarning
        );
    }
}
