using System.Text.RegularExpressions;

namespace Mapvolt.Host.Tests;

/// <summary>Format 1 of the file of keys, and a damaged line decided per line.</summary>
public sealed class KeyFileLineTests
{
    private static readonly Random Seed = new(2026);
    private static readonly TestKey K = TestKey.Make(Seed);
    private static readonly TestKey L = TestKey.Make(Seed);
    private static readonly TestKey M = TestKey.Make(Seed);
    private static readonly TestKey N = TestKey.Make(Seed);

    [Fact]
    public void Good_lines_give_their_clients_and_others_give_none()
    {
        using var rig = new KeyRig();
        rig.Applies(
            KeyRig.Content(
                K.Line(),
                L.Line("portal", $",\"expires\":\"2027-06-30\",\"note\":\"{new string('n', 100)}\"")
            )
        );

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
        Assert.Null(rig.File.ClientOf(M.Key));
        Assert.Null(rig.File.ClientOf(K.Hash)); // the hash is no key
        Assert.Null(rig.File.Problem);
    }

    [Theory]
    [InlineData(",\"revokd\":\"2026-12-15\"")] // an unknown name, a typo of revoked
    [InlineData(",\"Revoked\":\"2026-12-15\"")]
    [InlineData(",\"client\":\"portal\"")] // a repeated name
    [InlineData(",\"note\":\"a\",\"note\":\"b\"")]
    [InlineData(",\"revoked\":true")] // wrong types
    [InlineData(",\"revoked\":null")]
    [InlineData(",\"expires\":20270630")]
    [InlineData(",\"expires\":\"soon\"")]
    [InlineData(",\"expires\":\"2027-02-30\"")] // no such day
    [InlineData(
        ",\"note\":\"nnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnn\""
    )] // 101
    public void A_line_that_is_not_exactly_format_1_makes_its_own_key_invalid(string more) =>
        OnlyItsKeyIsInvalid(K.Line(more: more));

    [Theory]
    [InlineData(0)] // upper case
    [InlineData(11)] // shorter
    [InlineData(64)] // the whole hash
    public void An_id_that_is_not_the_first_12_characters_of_the_hash_makes_the_key_invalid(int length) =>
        OnlyItsKeyIsInvalid(
            K.Line()
                .Replace(
                    $"\"id\":\"{K.Id}\"",
                    $"\"id\":\"{(length == 0 ? K.Id.ToUpperInvariant() : K.Hash[..length])}\"",
                    StringComparison.Ordinal
                )
        );

    [Fact]
    public void A_line_without_created_or_with_a_number_for_it_makes_the_key_invalid()
    {
        OnlyItsKeyIsInvalid(K.Line().Replace(",\"created\":\"2026-12-14\"", "", StringComparison.Ordinal));
        OnlyItsKeyIsInvalid(K.Line().Replace("\"2026-12-14\"", "20261214", StringComparison.Ordinal));
    }

    private static void OnlyItsKeyIsInvalid(string damaged)
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(L.Line("portal"), M.Line(), N.Line("portal"), damaged));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("portal", rig.File.ClientOf(L.Key));
        Assert.Equal("planning", rig.File.ClientOf(M.Key));
        Assert.NotNull(rig.File.Problem);
        // The log names the line number, never its text.
        var log = string.Join("\n", rig.Logs.Lines.Select(l => l.Text));
        Assert.Matches(new Regex(@"\b5\b"), log);
        Assert.DoesNotContain(K.Hash, log, StringComparison.Ordinal);
        Assert.DoesNotContain(K.Id, log, StringComparison.Ordinal);

        rig.Applies(KeyRig.Content(L.Line("portal"), M.Line(), N.Line("portal"), K.Line()));
        Assert.Equal("planning", rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.Problem);
    }

    [Theory]
    [InlineData(",\"revoked\":\"2026-12-15\"")]
    [InlineData(",\"expires\":\"2026-12-01\"")]
    [InlineData(",\"expires\":\"2027-06-30\",\"revoked\":\"2026-12-19\"")]
    [InlineData(",\"revoked\":\"2027-01-03\"")] // a date to come revokes at once
    public void Revoked_and_expired_keys_are_invalid(string more)
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line(more: more), L.Line()));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
    }

    [Fact]
    public void A_key_expires_on_the_clock_without_a_change_of_the_file()
    {
        using var rig = new KeyRig();
        var content = KeyRig.Content(K.Line(more: ",\"expires\":\"2026-12-25\""), L.Line());
        rig.Applies(content);
        Assert.Equal("planning", rig.File.ClientOf(K.Key));

        rig.Clock.Advance(TimeSpan.FromDays(7));
        rig.Reads(content);

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
    }

    [Theory]
    [InlineData(",\"revoked\":\"2026-12-15\"", false)]
    [InlineData(",\"revoked\":\"2026-12-15\"", true)]
    [InlineData(",\"expires\":\"2026-12-01\"", false)]
    [InlineData(",\"revokd\":\"2026-12-15\"", true)]
    public void One_hash_on_two_lines_is_invalid_if_either_is_revoked_expired_or_damaged(string more, bool badFirst)
    {
        using var rig = new KeyRig();
        string[] lines = badFirst ? [K.Line(more: more), K.Line()] : [K.Line(), K.Line(more: more)];
        rig.AppliesOnce(KeyRig.Content([L.Line(), .. lines]));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
    }

    [Fact]
    public void One_hash_on_two_good_lines_of_one_client_is_valid()
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line(), L.Line(), K.Line()));

        Assert.Equal("planning", rig.File.ClientOf(K.Key));
    }

    [Fact]
    public void A_revoking_line_that_is_cut_still_holds_its_hash_and_the_key_is_invalid()
    {
        using var rig = new KeyRig();
        var cut = K.Line(more: ",\"revoked\":\"2026-12-15\"").TrimEnd('}');
        rig.Applies(KeyRig.Content(K.Line(), cut, L.Line()));

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
    }

    [Fact]
    public void A_missing_last_newline_is_no_fault()
    {
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Format + L.Line() + "\n" + K.Line("portal"));

        Assert.Equal("portal", rig.File.ClientOf(K.Key));
        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.Null(rig.File.Problem);
    }

    [Fact]
    public void A_half_written_file_shows_the_keys_before_the_cut()
    {
        using var rig = new KeyRig();
        var whole = KeyRig.Content(L.Line(), K.Line());
        rig.Applies(whole[..(whole.Length - 40)]);

        Assert.Equal("planning", rig.File.ClientOf(L.Key));
        Assert.Null(rig.File.ClientOf(K.Key));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("too large")]
    [InlineData("not readable")]
    [InlineData("writable by others")]
    [InlineData("empty")]
    [InlineData("no format line")]
    [InlineData("format 2")]
    [InlineData("format as text")]
    public void Where_no_line_can_be_judged_no_key_is_valid(string why)
    {
        var lines = K.Line() + "\n" + L.Line() + "\n";
        var read = why switch
        {
            "missing" => KeyFileRead.Failed(KeyFileFault.Missing),
            "too large" => KeyFileRead.Failed(KeyFileFault.TooLarge),
            "not readable" => KeyFileRead.Failed(KeyFileFault.Unreadable),
            "writable by others" => KeyFileRead.Failed(KeyFileFault.WritableByOthers),
            "empty" => ScriptedFiles.Text(""),
            "no format line" => ScriptedFiles.Text(lines),
            "format 2" => ScriptedFiles.Text("{\"format\":2}\n" + lines),
            _ => ScriptedFiles.Text("{\"format\":\"1\"}\n" + lines),
        };
        using var rig = new KeyRig();
        rig.Applies(KeyRig.Content(K.Line(), L.Line()));

        rig.Reads(read, read);

        Assert.Null(rig.File.ClientOf(K.Key));
        Assert.Null(rig.File.ClientOf(L.Key));
        Assert.NotNull(rig.File.Problem);
    }

    [Fact]
    public void Each_change_logs_the_counts_and_never_a_note_or_a_hash()
    {
        using var rig = new KeyRig();
        var note = ",\"note\":\"QGIS, room 204\"";
        rig.Applies(
            KeyRig.Content(
                K.Line(more: note),
                L.Line(more: note),
                M.Line("portal", note),
                N.Line(more: ",\"revoked\":\"2026-12-15\"" + note)
            )
        );

        var log = rig.Logs.Lines.Select(l => l.Text).ToArray();
        Assert.Contains("keys read: 3 valid (planning 2, portal 1), 1 revoked, 0 expired, 0 damaged", log);
        Assert.All(log, line =>
        {
            Assert.DoesNotContain("room 204", line, StringComparison.Ordinal);
            Assert.All([K, L, M, N], k => Assert.DoesNotContain(k.Hash, line, StringComparison.Ordinal));
        });
    }
}
