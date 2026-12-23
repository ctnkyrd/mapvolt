namespace Mapvolt.Host.Tests;

/// <summary>
/// A stored revision is never deleted, so a document with a password in it is found before. The expected answers follow
/// from the rules for YAML, for a connection text and for an address, not from the code.
/// </summary>
public sealed class StoredPasswordsTests
{
    private static (int, string)[] In(string text, params (string Source, string Connection)[] resolved) =>
        [.. StoredPasswords.In(text, resolved)];

    private static string With(string password) =>
        $"Host=db.example.org;Database=maps;Username=reader;Password=\"{password.Replace("\"", "\"\"")}\"";

    [Theory]
    [InlineData("hunter2", "# the password is hunter2")]
    [InlineData("hunter2", "title: hunter2")]
    [InlineData("hunter2", "title: \"hunter2\"")]
    [InlineData("hunter2", "{a: hunter2}")]
    [InlineData("hunter2", "postgresql://reader:hunter2@db/maps")]
    [InlineData("hunter2", "a_hunter2-b")]
    [InlineData("gis", "table: gis.roads")]
    [InlineData("postgis", "title: postgis")]
    [InlineData("postgis", "mytype: postgis")]
    [InlineData("postgis", "type: postgis # postgis")]
    [InlineData("!key!", "a!key!b")]
    [InlineData("şifre", "# ŞİFRE, şifre")]
    [InlineData("two words", "# two words")]
    [InlineData("a\\b\"c", "title: \"a\\\\b\\\"c\"")]
    [InlineData("it's", "title: 'it''s'")]
    [InlineData("say \"hi\"", "Password=\"say \"\"hi\"\"\"")]
    [InlineData("p@ss/w:rd", "postgresql://reader:p%40ss%2Fw%3Ard@db/maps")]
    [InlineData("p@ss!'(1)*", "postgresql://reader:p%40ss!'(1)*@db/maps")] // as a browser or a person writes it
    [InlineData("p@ss!'(1)*", "postgresql://reader:p%40ss%21%27%281%29%2A@db/maps")] // as .NET does
    public void A_password_is_found_in_every_form_that_an_accident_gives_it(string password, string line)
    {
        Assert.Equal([(3, "city")], In($"version: 1\n\n{line}\nlayers: {{}}", ("city", With(password))));
    }

    [Theory]
    [InlineData("gis", "type: postgis")]
    [InlineData("postgis", "type: postgis")]
    [InlineData("postgis", "city: {type:   \"postgis\", connection: \"env:X\"}")]
    [InlineData("postgis", "  type: 'postgis'")]
    [InlineData("hunter2", "title: hunter22")]
    [InlineData("hunter2", "title: xhunter2")]
    [InlineData("gis", "title: coğgis")]
    [InlineData("hunter2", "title: Hunter2")]
    [InlineData("", "title: \"\"")]
    [InlineData("hunter2", "# reader at db.example.org in maps")]
    public void A_part_of_a_word_the_type_of_a_source_and_other_values_are_no_password(string password, string line)
    {
        Assert.Empty(In($"version: 1\n{line}\n", ("city", With(password))));
    }

    [Theory]
    [InlineData("Password=hunter2")]
    [InlineData("PASSWORD = hunter2 ;Host=x")]
    [InlineData("Host=x;Pwd=hunter2")]
    [InlineData("Host=x;psw='hunter2'")]
    [InlineData("SSL Password=hunter2")]
    [InlineData("SslPassword=hunter2;Password=other")]
    public void Every_name_of_a_password_counts(string connection) =>
        Assert.Equal([(1, "city")], In("# hunter2", ("city", connection)));

    [Fact]
    public void A_whole_connection_text_is_found_also_without_a_password_and_every_line_is_named_once_in_order()
    {
        const string Trusted = "Host=db.example.org;Database=maps";
        var text = $"# x\r\n# b-pass b-pass\r\n# {Trusted};\r\n# a-pass, b-pass";

        Assert.Equal(
            [(2, "b"), (3, "trusted"), (4, "a"), (4, "b")],
            In(text, ("trusted", Trusted + "\n"), ("b", With("b-pass")), ("a", With("a-pass")))
        );
    }
}
