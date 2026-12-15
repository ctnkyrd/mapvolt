using System.Text;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The file of keys is foreign input. A fixed seed, so a failure repeats. A broken line can only remove a key: no edit
/// of a few bytes makes a revoked or expired key valid, or a key valid that was not.
/// </summary>
public sealed class KeyFileFuzzTests
{
    private const int Rounds = 2_000;

    // At the start there is no state before. Never a digit, a letter of hexadecimal, a dash, a closing brace or a line
    // break: such an edit could write a new date or hash, or end a line early so that a revoked line loses its tail.
    private static readonly byte[] StartEdits =
    [
        .. "ghijklmnopqrstuvwxyzGHIJKLMNOPQRSTUVWXYZ \t\":,{[]\\"u8,
        0x00,
        0xC3,
        0xFF,
    ];

    // While running, every byte but a digit, which could write a new and legitimate date.
    private static readonly byte[] RunningEdits =
    [
        .. Enumerable.Range(0, 256).Where(b => b is < '0' or > '9').Select(b => (byte)b),
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_few_edited_bytes_never_make_a_key_valid_that_was_not(bool running)
    {
        var edits = running ? RunningEdits : StartEdits;
        var random = new Random(4713);
        var keys = Enumerable.Range(0, 6).Select(_ => TestKey.Make(random)).ToArray();
        var good = keys[..3];
        var text = KeyRig.Content(
            good[0].Line(),
            good[1].Line("portal", ",\"expires\":\"2027-06-30\",\"note\":\"room 204\""),
            keys[3].Line(more: ",\"revoked\":\"2026-12-10\""),
            good[2].Line(),
            keys[4].Line("portal", ",\"expires\":\"2026-12-01\""),
            keys[5].Line(more: ",\"expires\":\"2027-06-30\",\"revoked\":\"2026-12-10\"")
        );
        var original = Encoding.UTF8.GetBytes(text);

        for (var round = 0; round < Rounds; round++)
        {
            var bytes = original.ToList();
            for (var edit = random.Next(1, 4); edit > 0; edit--)
            {
                var at = random.Next(bytes.Count);
                switch (random.Next(3))
                {
                    case 0:
                        bytes.RemoveAt(at);
                        break;
                    case 1:
                        bytes.Insert(at, edits[random.Next(edits.Length)]);
                        break;
                    default:
                        bytes[at] = edits[random.Next(edits.Length)];
                        break;
                }
            }

            using var rig = new KeyRig();
            if (running)
            {
                rig.AppliesOnce(text);
            }
            rig.Reads(KeyFileRead.Of([.. bytes]), KeyFileRead.Of([.. bytes]));

            foreach (var key in keys)
            {
                var client = rig.File.ClientOf(key.Key);
                Assert.True(
                    client is null || good.Contains(key),
                    $"Round {round}: key {Array.IndexOf(keys, key)} became valid in\n{Encoding.UTF8.GetString([.. bytes])}"
                );
            }
        }
    }

    [Fact]
    public void Noise_never_fails_and_a_valid_key_has_its_hash_in_the_text()
    {
        var random = new Random(4714);
        var keys = Enumerable.Range(0, 3).Select(_ => TestKey.Make(random)).ToArray();
        string[] pieces =
        [
            "{\"format\":1}",
            "{\"format\":1",
            keys[0].Line(),
            keys[1].Line("portal"),
            keys[2].Line(more: ",\"revoked\":\"2026-12-10\""),
            "\"sha256\":",
            "\"revoked\":",
            "{",
            "}",
            "\n",
            "\r\n",
            "\"",
            "\\u0000",
            "null",
            "[1,2]",
            "1e999",
            "\"2026-02-30\"",
            "é€😀İ",
        ];
        for (var round = 0; round < Rounds; round++)
        {
            var text = new StringBuilder();
            for (var piece = random.Next(0, 12); piece > 0; piece--)
            {
                text.Append(pieces[random.Next(pieces.Length)]);
            }
            var bytes = Encoding.UTF8.GetBytes(text.ToString());
            if (random.Next(4) == 0 && bytes.Length > 0)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            using var rig = new KeyRig();
            rig.Reads(KeyFileRead.Of(bytes), KeyFileRead.Of(bytes));

            foreach (var key in keys)
            {
                if (rig.File.ClientOf(key.Key) is not null)
                {
                    Assert.Contains(
                        $"\"sha256\":\"{key.Hash}\"",
                        Encoding.UTF8.GetString(bytes),
                        StringComparison.Ordinal
                    );
                }
            }
            _ = rig.File.Problem;
        }
    }
}
