using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The file of keys at its edges: damaged lines while running, what a damaged line names, the memory of revoked
/// hashes, one hash for two clients, habits of editors, days, size and health.
/// </summary>
public sealed class KeyFileEdgeTests : IDisposable
{
    private const string Revoked = ",\"revoked\":\"2026-12-15\"";
    private static readonly Random Seed = new(1215);
    private static readonly TestKey K = TestKey.Make(Seed);
    private static readonly TestKey L = TestKey.Make(Seed);
    private static readonly TestKey M = TestKey.Make(Seed);

    private readonly string _folder = Directory.CreateTempSubdirectory("mapvolt-keys-edge-").FullName;

    /// <summary>A revoked line of K that lost a character of its hash, or that was split after <c>created</c>.</summary>
    private static string Broken(string how) =>
        how == "cut"
            ? K.Line(more: Revoked).Replace(K.Hash, K.Hash.Remove(30, 1), StringComparison.Ordinal)
            : K.Line(more: Revoked).Replace(",\"revoked\"", "}\n,\"revoked\"", StringComparison.Ordinal);

    private static string Log(KeyRig rig) => string.Join("\n", rig.Logs.Lines.Select(l => l.Text));

    [Theory]
    [InlineData("cut")]
    [InlineData("split")]
    public void A_cut_or_split_revoked_line_never_brings_its_key_back_while_running(string how)
    {
        using var rig = new KeyRig();
        rig.AppliesOnce(KeyRig.Content(K.Line(), K.Line(more: Revoked), L.Line())); // nothing is remembered
        Assert.Null(rig.File.ClientOf(K.Key));

        rig.Applies(KeyRig.Content(K.Line(), Broken(how), L.Line()));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
    }

    [Theory]
    [InlineData("cut", 3, null)] // the id still names the key
    [InlineData("split", 4, "planning")] // the rest names no key, and nothing was before
    public void At_the_start_the_lines_apply_as_they_are_and_the_damage_is_reported(string how, int line, string? k)
    {
        using var rig = new KeyRig();

        rig.Applies(KeyRig.Content(K.Line(), Broken(how), L.Line()));

        Assert.Equal(k, rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
        Assert.Matches(new Regex($@"\b{line}\b"), Log(rig));
        Assert.DoesNotContain(K.Id, Log(rig), StringComparison.Ordinal);
    }

    [Fact]
    public void A_new_key_or_a_new_client_waits_while_a_line_is_damaged()
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line(), L.Line()));

        rig.Applies(KeyRig.Content(K.Line(), L.Line(), M.Line(), "{\"oops\""));
        Assert.Null(rig.File.ClientOf(M.Key));
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.NotNull(rig.File.Problem);
        Assert.Contains(rig.Logs.Lines, l => l.Level == LogLevel.Warning);
        rig.Applies(KeyRig.Content(K.Line(), L.Line(), M.Line(), "{\"oops\":1")); // damaged again: still waiting
        Assert.Null(rig.File.ClientOf(M.Key));

        rig.Applies(KeyRig.Content(K.Line(), L.Line(), M.Line()));
        Assert.Equal("planning", rig.File.ClientOf(M.Key));
        Assert.Null(rig.File.Problem);

        rig.Applies(KeyRig.Content(K.Line("portal"), L.Line(), M.Line(), "{\"oops\""));
        Assert.Null(rig.File.ClientOf(K.Key));
        rig.Applies(KeyRig.Content(K.Line("portal"), L.Line(), M.Line()));
        Assert.Equal("portal", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void A_damaged_line_names_the_keys_of_the_12_digits_after_its_id_and_its_hash()
    {
        using (var rig = new KeyRig())
        {
            var mixed = K.Line(more: ",\"x\":1")
                .Replace($"\"id\":\"{K.Id}\"", $"\"id\":\"{L.Id}\"", StringComparison.Ordinal);
            rig.Applies(KeyRig.Content(K.Line(), L.Line(), M.Line(), mixed));
            Assert.Null(rig.File.ClientOf(K.Key));
            Assert.Null(rig.File.ClientOf(L.Key));
            Assert.Equal("planning", rig.File.ClientOf(M.Key));
        }
        using (var rig = new KeyRig())
        {
            rig.Applies(KeyRig.Content(L.Line(), M.Line(), M.Line()[..30])); // cut after the id
            Assert.Null(rig.File.ClientOf(M.Key));
            Assert.Equal("planning", rig.File.ClientOf(L.Key));
        }
    }

    [Theory]
    [InlineData(Revoked + ",\"x\":\"y\"")]
    [InlineData(Revoked + ",\"revoked\":\"2026-12-16\"")]
    public void Only_exact_lines_with_revoked_enter_the_memory_of_revoked_hashes(string more)
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line(), L.Line()));

        rig.Applies(KeyRig.Content(K.Line(more: more), L.Line()));
        Assert.Null(rig.File.ClientOf(K.Key));
        rig.Applies(KeyRig.Content(K.Line(), L.Line()));

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void One_hash_for_two_clients_is_no_valid_key_and_both_lines_are_damaged()
    {
        using var rig = new KeyRig();

        rig.Applies(KeyRig.Content(K.Line(), K.Line("portal"), L.Line()));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
        Assert.Contains("keys read: 1 valid (planning 1), 0 revoked, 0 expired, 2 damaged", Log(rig));
    }

    [Fact]
    public void A_mark_of_order_carriage_returns_spaces_and_blank_lines_change_nothing()
    {
        using var rig = new KeyRig();
        var spaced = K.Line().Replace("{", "{ ").Replace("\",\"", "\" ,\t\"").Replace("\":\"", "\" : \"");

        rig.Applies("﻿{\"format\":1}\r\n" + spaced + "\r\n\r\n" + L.Line("portal") + "\r\n");

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
        Assert.Null(rig.File.Problem);
    }

    [Theory]
    [InlineData("{\"format\":1}")]
    [InlineData("# QGIS, room 204")]
    [InlineData("// QGIS, room 204")]
    public void A_second_format_line_or_a_comment_damages_its_line_and_blank_lines_count(string bad)
    {
        using var rig = new KeyRig();

        rig.Applies(KeyRig.Format + "\n" + bad + "\n" + K.Line() + "\n" + L.Line() + "\n");

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
        Assert.Matches(new Regex(@"\b3\b"), Log(rig));
        Assert.DoesNotContain("room 204", Log(rig), StringComparison.Ordinal);
    }

    [Fact]
    public void A_line_that_is_not_UTF_8_is_damaged()
    {
        using var rig = new KeyRig();
        var read = KeyFileRead.Of([
            .. Encoding.UTF8.GetBytes(KeyRig.Content(K.Line())),
            0xFF,
            0xFE,
            0x0A,
            .. Encoding.UTF8.GetBytes(L.Line()),
        ]);

        rig.Reads(read, read);

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
    }

    [Fact]
    public void A_key_is_valid_through_its_expires_day_in_UTC_and_its_end_is_logged()
    {
        using var rig = new KeyRig();
        var content = KeyRig.Content(K.Line(more: ",\"expires\":\"2026-12-20\""), L.Line());
        rig.Applies(content);

        rig.Clock.Advance(new DateTimeOffset(2026, 12, 20, 23, 59, 59, TimeSpan.Zero) - rig.Clock.GetUtcNow());
        rig.File.Check();
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));

        rig.File.Check();
        Assert.Contains("keys read: 1 valid (planning 1), 0 revoked, 1 expired, 0 damaged", Log(rig));
    }

    [Fact]
    public void A_file_of_exactly_1_MiB_is_read_whole()
    {
        var path = Path.Combine(_folder, "keys");
        File.WriteAllBytes(path, new byte[1024 * 1024]);

        Assert.Equal(1024 * 1024, KeyFileSystem.Instance.Read(path).Content?.Length);
    }

    [Fact]
    public async Task With_the_variable_set_a_missing_file_makes_the_server_degraded_and_still_ready()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HostProcess.StartAsync(
            "version: 1\n",
            new Dictionary<string, string> { [KeyFile.Variable] = Path.Combine(_folder, "none") }
        );

        using var answer = await host.Client.GetAsync("/health/ready", ct);

        Assert.Equal(200, (int)answer.StatusCode);
        Assert.Equal("{\"status\":\"degraded\"}", await answer.Content.ReadAsStringAsync(ct));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
