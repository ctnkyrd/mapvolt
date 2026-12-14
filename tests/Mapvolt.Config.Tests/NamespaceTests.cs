namespace Mapvolt.Config.Tests;

/// <summary>
/// <c>wfs.namespace</c> is repeated at every layer and kept by clients in their projects, so it must be an address or a
/// URN that is ours to name and that every client reads the same. The line and the column are those of the value.
/// </summary>
public sealed class NamespaceTests
{
    private const string Example = "https://maps.example.org/gis/features";

    private const string Standard =
        "wfs.namespace: this namespace belongs to a standard. Write an address of your own, for example "
        + Example
        + ", or leave the key out.";

    private const string Unusable =
        "wfs.namespace: the value (not shown) cannot be a namespace. Write an address that starts with http://, "
        + "https:// or urn:, for example "
        + Example
        + ". Use only the letters a to z, digits and - . _ ~ : / with at most one #, and write any other character as % "
        + "and two hex digits. A ? is not possible, because QGIS cuts the name there.";

    /// <summary>Replaces the namespace of the example of the specification. The text is written as quoted YAML.</summary>
    private static (ParseResult Result, int Line) Parse(string text)
    {
        var lines = Config.Tests.Example.Text.Split('\n').ToList();
        var index = lines.FindIndex(line => line.TrimStart().StartsWith("namespace:", StringComparison.Ordinal));
        Assert.True(index >= 0, "The example has no namespace.");
        lines[index] =
            $"  namespace: \"{text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        return (ConfigurationDocument.Parse(string.Join('\n', lines)), index + 1);
    }

    private static void AssertRefused(string text, string message)
    {
        var (result, line) = Parse(text);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, e => e.Path == "wfs.namespace");
        Assert.Equal((line, 14, message), (error.Line, error.Column, error.Message));
        Assert.Single(result.Errors); // nothing else is wrong with the document
        // Short texts such as "urn:" are part of the advice. The others must not be repeated: they may hold a password.
        Assert.True(
            message.Contains(text, StringComparison.Ordinal) || !error.Message.Contains(text, StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData("http://www.w3.org/XML/1998/namespace")]
    [InlineData("http://www.w3.org/2000/xmlns/")]
    [InlineData("https://www.w3.org/2001/XMLSchema")]
    [InlineData("HTTPS://WWW.W3.ORG/x")]
    [InlineData("https://Www.OpenGIS.net/wfs/2.0")]
    [InlineData("http://www.opengis.net")]
    [InlineData("http://www.opengis.net:8080/gml/3.2")]
    [InlineData("https://www.w3.org:443")]
    [InlineData("http://www.w3.org./x")] // a dot at the end is the same host
    public void An_address_at_a_standard_is_refused(string address) => AssertRefused(address, Standard);

    [Theory]
    // No address: nothing before it says that it is one. On macOS and Linux Uri reads a path as a file.
    [InlineData("/tmp/x")]
    [InlineData("/")]
    [InlineData("file:///tmp/x")]
    [InlineData("tmp/x")]
    [InlineData("example.org/features")]
    [InlineData("ftp://maps.example.org/features")]
    [InlineData("mailto:a@example.org")]
    // Not a whole address or URN.
    [InlineData("http://")]
    [InlineData("https:///features")]
    [InlineData("urn:")]
    [InlineData("urn:a")]
    [InlineData("urn:a:")]
    [InlineData("urn::b")]
    [InlineData("https://maps.example.org:99999/x")]
    // Not visible ASCII.
    [InlineData("a b")]
    [InlineData("https://maps.example.org/a b")]
    [InlineData("https://maps.example.org/ğ")]
    [InlineData("urn:mapvolt:İlçe")]
    [InlineData("urn:mapvolt:\U0001F5FA")]
    [InlineData("urn:mapvolt:\uFFFE")]
    [InlineData("urn:mapvolt:\u00A0x")] // no-break space
    // QGIS joins the namespace and the name with a question mark, and cuts at the first one.
    [InlineData("https://maps.example.org/?a=1&b=2")]
    [InlineData("https://maps.example.org/gis?")]
    [InlineData("urn:mapvolt:a?b")]
    // Not possible in an address: libxml2 then refuses the whole document.
    [InlineData("https://maps.example.org/{x}")]
    [InlineData("https://maps.example.org/[x]")]
    [InlineData("https://maps.example.org/<x>")]
    [InlineData("https://maps.example.org/a\"b")]
    [InlineData("https://maps.example.org/a\\b")]
    [InlineData("https://maps.example.org/a|b")]
    [InlineData("https://maps.example.org/a^b")]
    [InlineData("https://maps.example.org/a`b")]
    [InlineData("https://maps.example.org/%zz")]
    [InlineData("https://maps.example.org/%3")]
    [InlineData("https://maps.example.org/%")]
    [InlineData("https://maps.example.org/a#b#c")]
    [InlineData("https://maps.example.org:/x")]
    [InlineData("https://:80/x")]
    [InlineData("https://[::1]/x")]
    [InlineData("urn:a:]]>")]
    // Signs of XML, or of the list of namespaces in a request.
    [InlineData("https://maps.example.org/a&b")]
    [InlineData("https://maps.example.org/a'b")]
    [InlineData("https://maps.example.org/a(b")]
    [InlineData("https://maps.example.org/a)b")]
    [InlineData("https://maps.example.org/a,b")]
    [InlineData("https://maps.example.org/a!b")]
    [InlineData("https://maps.example.org/a$b")]
    [InlineData("https://maps.example.org/a*b")]
    [InlineData("https://maps.example.org/a+b")]
    [InlineData("https://maps.example.org/a;b")]
    [InlineData("https://maps.example.org/a=b")]
    // Not ASCII, but "the same letter" for a comparison that ignores capitals: Kelvin sign, long s, Turkish i.
    [InlineData("https://maps.example.org/\u212A")]
    [InlineData("https://\u212A.example.org/x")]
    [InlineData("urn:\u212A:x")]
    [InlineData("http\u017F://maps.example.org/x")]
    [InlineData("https://maps.example.org/\u0130l\u0131")]
    // The address starts right, but nothing like it follows.
    [InlineData("http:maps.example.org/x")]
    [InlineData("https:/maps.example.org/x")]
    // Looks like a user name.
    [InlineData("https://user@maps.example.org/features")]
    [InlineData("urn:mapvolt:a@b")]
    public void Text_that_is_no_namespace_is_refused(string text) => AssertRefused(text, Unusable);

    [Theory]
    [InlineData("urn:mapvolt:features")]
    [InlineData("URN:Example:Maps")]
    [InlineData("urn:a:b:c")]
    [InlineData(Example)]
    [InlineData("HTTPS://Maps.Example.Org/x")]
    [InlineData("http://maps.example.org/gis/features")]
    [InlineData("https://maps.example.org/gis#features")]
    [InlineData("https://maps.example.org:8080/x#")]
    [InlineData("https://maps.example.org/%C4%B0l%c3%a7e")]
    [InlineData("https://xn--mller-kva.example/a-b.c_d~e:f")]
    [InlineData("urn:example:maps:%20#x")]
    [InlineData("https://maps.example.org/gis/features/")]
    [InlineData("https://maps.example.org:8443")]
    [InlineData("https://www.w3.org.example.org/features")] // another host
    [InlineData("https://www.opengis.net.example.org/features")]
    [InlineData("https://example.org/www.w3.org/features")] // a path is no host
    [InlineData("https://w3.org/features")]
    public void An_address_or_urn_of_anybody_else_is_kept_as_it_is(string text)
    {
        var (result, _) = Parse(text);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors));
        Assert.Equal(text, result.Document.Server.FeatureNamespace);
    }
}
