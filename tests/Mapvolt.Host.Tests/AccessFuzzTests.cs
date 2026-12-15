using System.Text;
using static Mapvolt.Host.Tests.AccessHost;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The <c>Authorization</c> header is foreign input. Valid values are changed by a few characters, and a judge written
/// here from the one rule of schemes and the form of a key says what each value must get. A fixed seed, so a failure repeats.
/// </summary>
public sealed class AccessFuzzTests
{
    private const int Rounds = 1_500;

    private const string Visible =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=-_.:,;\"'\\ \t!#$%&()*<>?@[]^`{|}~";

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private enum Expect
    {
        Refused,
        Planning,
        Stranger,
    }

    /// <summary>
    /// <c>Basic</c> or <c>Bearer</c> in any ASCII case, one or more spaces and no tab, then one token and nothing after
    /// it. Bearer: the token is the key. Basic: standard Base64 padded to a multiple of 4, and the password, all after the
    /// first colon, is the key. The framework has removed white space at both ends; 1,024 characters at most.
    /// </summary>
    private static Expect Judge(string value, AccessHost host)
    {
        var text = value.Trim(' ', '\t');
        var space = text.IndexOf(' ', StringComparison.Ordinal);
        if (text.Length > 1024 || space < 0)
        {
            return Expect.Refused;
        }
        var (scheme, token) = (text[..space], text[space..].TrimStart(' '));
        if (token.Length == 0 || token.Any(c => c is ' ' or '\t'))
        {
            return Expect.Refused;
        }
        var password =
            SameLetters(scheme, "bearer") ? token
            : SameLetters(scheme, "basic") ? Password(token)
            : null;
        return password == host.PlanningKey.Key ? Expect.Planning
            : password == host.SurveyorsKey.Key ? Expect.Stranger
            : Expect.Refused;
    }

    private static bool SameLetters(string text, string lower) =>
        text.Length == lower.Length
        && text.Select((c, i) => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c).SequenceEqual(lower);

    /// <summary>Decoded here, so that the unused bits of the last character are ignored as the rule says.</summary>
    private static string? Password(string token)
    {
        var padding = token.Length - token.TrimEnd('=').Length;
        var body = token[..^padding];
        if (token.Length % 4 != 0 || padding > 2 || body.Any(c => !Alphabet.Contains(c, StringComparison.Ordinal)))
        {
            return null;
        }
        var bytes = new List<byte>();
        for (var at = 0; at < token.Length; at += 4)
        {
            var group = token
                .Substring(at, 4)
                .Select(c => c == '=' ? 0 : Alphabet.IndexOf(c, StringComparison.Ordinal));
            var bits = group.Aggregate(0, (sum, six) => (sum << 6) | six);
            bytes.AddRange([(byte)(bits >> 16), (byte)(bits >> 8), (byte)bits]);
        }
        var decoded = bytes.Take(bytes.Count - padding).ToArray();
        var colon = Array.IndexOf(decoded, (byte)':');
        return colon < 0 ? null : Encoding.Latin1.GetString(decoded[(colon + 1)..]);
    }

    private static string Mutate(Random random, AccessHost host)
    {
        var keys = new[] { host.PlanningKey, host.SurveyorsKey, host.RevokedKey, host.UnknownKey };
        var key = keys[random.Next(keys.Length)];
        var user = new string(Visible[random.Next(Visible.Length)], random.Next(0, 4)).Replace(":", "");
        var value = random.Next(7) switch
        {
            0 or 1 => Bearer(key),
            2 or 3 => Basic(key, user),
            // Around 1 KB: a user name of 713 letters gives 1,022 characters, one of 716 gives 1,026.
            4 => Basic(key, new string('u', random.Next(700, 730))),
            5 => "Basic "
                + Convert.ToBase64String([.. Enumerable.Range(0, random.Next(60)).Select(_ => (byte)random.Next(256))]),
            _ => new string([
                .. Enumerable.Range(0, random.Next(80)).Select(_ => Visible[random.Next(Visible.Length)]),
            ]),
        };
        var text = new StringBuilder(value);
        for (var edit = random.Next(0, 4); edit > 0; edit--)
        {
            var at = random.Next(text.Length + 1);
            var c = Visible[random.Next(Visible.Length)];
            switch (random.Next(7))
            {
                case 0 when at < text.Length:
                    text.Remove(at, 1);
                    break;
                case 1:
                    text.Insert(at, c);
                    break;
                case 2 when at < text.Length:
                    text[at] = c;
                    break;
                case 3 when at < text.Length:
                    text[at] = char.IsUpper(text[at])
                        ? char.ToLowerInvariant(text[at])
                        : char.ToUpperInvariant(text[at]);
                    break;
                case 4:
                    text.Insert(Math.Min(6, text.Length), new string(' ', random.Next(1, 3)));
                    break;
                case 5:
                    text.Append(", ").Append(Bearer(keys[random.Next(keys.Length)]));
                    break;
                default:
                    text.Insert(0, new string('A', random.Next(900, 1100)) + " ");
                    break;
            }
        }
        return text.ToString();
    }

    [Fact]
    public async Task Any_header_gets_401_403_or_the_view_of_its_client_never_the_public_view_and_never_an_error()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var random = new Random(4731);
        var sent = new List<string>();

        for (var round = 0; round < Rounds; round++)
        {
            var value = Mutate(random, host);
            sent.Add(value);
            var expect = Judge(value, host);
            var target = round % 3 == 0 ? WfsCapabilities : WmsCapabilities;
            var answer = await host.GetAsync(target, value);
            var what = $"round {round}, '{value}' ({expect}) on {target}";

            var client = answer.Status == 200 && answer.Body.Contains("parcels", StringComparison.Ordinal);
            var refused = answer.Status == 401 && answer.Body.Contains(NoValidKey, StringComparison.Ordinal);
            var allowed = expect switch
            {
                Expect.Planning => client,
                Expect.Stranger => answer.Status == 403,
                _ => refused,
            };
            Assert.True(allowed, $"{what}: {answer}");
            Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: true, what));
            if (value.Trim().Length >= 12)
            {
                Assert.DoesNotContain(value.Trim(), answer.Body, StringComparison.Ordinal);
            }
        }

        Assert.DoesNotContain(host.Logs.Lines, l => l.Text.Contains("mvk1_", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Lines, l =>
            sent.Any(v => v.Trim().Length >= 16 && l.Text.Contains(v.Trim(), StringComparison.Ordinal))
        );
    }

    [Fact]
    public async Task Without_clients_any_header_gets_the_answer_of_today_with_no_store()
    {
        await using var host = await StartAsync();
        host.Activate(host.Open());
        var today = await host.GetAsync(WmsCapabilities);
        var random = new Random(4732);

        for (var round = 0; round < Rounds / 5; round++)
        {
            var value = Mutate(random, host);
            var answer = await host.GetAsync(WmsCapabilities, value);

            Assert.True(answer.Status == 200 && answer.Body == today.Body, $"round {round}, '{value}': {answer}");
            Assert.Empty(AccessHeaderTests.Broken(answer, credential: true, clients: false, $"round {round}"));
        }
    }

    [Fact]
    public async Task Bytes_outside_of_visible_ASCII_get_400_or_401_and_the_server_goes_on()
    {
        await using var host = await StartAsync();
        host.Activate(host.Restricted());
        var random = new Random(4733);

        for (var round = 0; round < 200; round++)
        {
            var value = new StringBuilder(random.Next(2) == 0 ? Bearer(host.PlanningKey) : Basic(host.PlanningKey));
            for (var edit = random.Next(1, 4); edit > 0; edit--)
            {
                // Never a tab, which is white space in a header, nor CR or LF, which end it.
                var b = (char)(random.Next(3) == 0 ? random.Next(0x00, 0x09) : random.Next(0x7F, 0x100));
                value.Insert(random.Next(value.Length + 1), b);
            }
            var answer = await host.SendRawAsync(
                $"GET {WmsCapabilities} HTTP/1.1\r\nHost: maps\r\nAuthorization: {value}\r\n"
            );

            Assert.True(answer.Status is 400 or 401, $"round {round}: {answer}");
        }
        Assert.Equal(200, (await host.GetAsync("/health/live")).Status);
        Assert.Equal(200, (await host.GetAsync(WmsCapabilities)).Status);
    }
}
