namespace Mapvolt.Host.Tests;

/// <summary>The form and the hash of a key.</summary>
public sealed class AccessKeyTests
{
    [Fact]
    public void A_new_key_has_the_prefix_48_characters_its_own_form_and_never_repeats()
    {
        var keys = Enumerable.Range(0, 1_000).Select(_ => AccessKey.New()).ToArray();

        Assert.All(keys, key =>
        {
            Assert.Equal(48, key.Length);
            Assert.Matches("^mvk1_[A-Za-z0-9_-]{43}$", key); // Base64url without padding
            Assert.True(AccessKey.HasForm(key), key);
        });
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        // 32 random bytes: no character place may be the same in every key.
        Assert.All(Enumerable.Range(5, 42), i => Assert.True(keys.Select(k => k[i]).Distinct().Count() > 1, $"{i}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("mvk1_")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh")] // 47
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8A")] // 49
    [InlineData("MVK1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8")]
    [InlineData("mvk2_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8")]
    [InlineData("xmvk1AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMU FRYXGBkaGxwdHh")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMU%FRYXGBkaGxwdHh")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUİRYXGBkaGxwdHh8")] // a Turkish capital I is a letter, but no Base64
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUéRYXGBkaGxwdHh8")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMU٣RYXGBkaGxwdHh8")] // an Arabic-Indic digit is a digit, but no Base64
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMU+RYXGBkaGxwdHh8")] // Base64, not Base64url
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMU/RYXGBkaGxwdHh8")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh=")] // padding
    public void A_text_of_another_form_is_no_key(string text) => Assert.False(AccessKey.HasForm(text));

    [Theory]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8")]
    [InlineData("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMU-RYXGBkaGxwdHh_")]
    public void A_key_of_the_form_is_accepted(string key) => Assert.True(AccessKey.HasForm(key));

    [Fact]
    public void The_hash_is_SHA_256_of_the_text_in_lower_case_hexadecimal()
    {
        // printf '%s' 'mvk1_AAEC...Hh8' | shasum -a 256
        Assert.Equal(
            "24eb0b699c0490c05bb229bd1e1e47e5b6faac2d46294a4405687ec1d32dafab",
            AccessKey.HashOf("mvk1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8")
        );
        var random = new Random(31);
        Assert.All(Enumerable.Range(0, 20).Select(_ => TestKey.Make(random)), k =>
            Assert.Equal(k.Hash, AccessKey.HashOf(k.Key))
        );
    }
}
