namespace Mapvolt.Config.Tests;

/// <summary>
/// The mistakes of <c>clients</c> and <c>access</c>, each with line and column. Positions are taken from the text of the
/// test, never from the reader: a value at its first character, a name at its first character, and a missing key where
/// the mapping that lacks it starts, as for every other missing key.
/// </summary>
[Trait("Package", "Access")]
public sealed class AccessErrorTests
{
    /// <summary>The advice of the error for a layer without <c>access</c>, word for word.</summary>
    public const string SayAccess = "Write `access: { public: all }` to keep it public, or name a client.";

    public const string NameRule = "[A-Za-z_][A-Za-z0-9_-]*";

    private const string Top = "version: 1\nsources:\n  city: { type: postgis, connection: env:CITY_DB }\n";

    /// <summary>The client planning, a public layer, and a layer for planning alone.</summary>
    public const string Valid =
        Top
        + "clients:\n  planning: {}\n"
        + "layers:\n"
        + "  roads:\n    source: city\n    table: t.roads\n    access: { public: all }\n"
        + "  parcels:\n    source: city\n    table: t.parcels\n    access: { planning: all }\n";

    /// <summary>A document with these clients and these layers.</summary>
    public static string Document(string? clients, params string[] layers) =>
        Top + (clients is null ? "" : $"clients: {clients}\n") + "layers:\n" + string.Concat(layers);

    /// <summary>A layer in block form; <paramref name="access"/> null: no key <c>access</c>.</summary>
    public static string Layer(string name, string? access) =>
        $"  {name}:\n    source: city\n    table: t.{name}\n"
        + (access is null ? "" : $"    access:{Space(access)}{access}\n");

    private static string Space(string value) => value.Length == 0 ? "" : " ";

    /// <summary>Line and column of the first character of <paramref name="marker"/>, after <paramref name="after"/>.</summary>
    public static (int Line, int Column) Where(string text, string marker, string after = "")
    {
        var start = text.IndexOf(after, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{after}' is not in the text");
        var at = text.IndexOf(marker, start + after.Length, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{marker}' is not in the text");
        var lineStart = text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        if (at == 0)
        {
            lineStart = 0;
        }
        return (text[..at].Count(c => c == '\n') + 1, at - lineStart + 1);
    }

    /// <summary>The one error of this key, at this place, in a document that is refused.</summary>
    public static ConfigurationError ErrorAt(string text, string path, (int Line, int Column) at)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.False(result.IsValid, $"The document was accepted:\n{text}");
        var error = Assert.Single(result.Errors, e => e.Path == path);
        Assert.True(
            (error.Line, error.Column) == at,
            $"{path}: expected at line {at.Line}, column {at.Column}, but: {error}\n{text}"
        );
        Assert.StartsWith(path + ": ", error.Message, StringComparison.Ordinal);
        return error;
    }

    [Fact]
    public void The_valid_document_of_these_tests_is_valid()
    {
        var result = ConfigurationDocument.Parse(Valid);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
    }

    // ---- access ----

    [Fact]
    public void A_layer_without_access_is_an_error_once_clients_exist_and_says_what_to_write()
    {
        var text = Document("{ planning: {} }", Layer("roads", null), Layer("parcels", "{ planning: all }"));

        var error = ErrorAt(text, "layers.roads.access", Where(text, "source", "  roads:"));

        Assert.Contains(SayAccess, error.Message, StringComparison.Ordinal);
        Assert.Single(ConfigurationDocument.Parse(text).Errors);
    }

    [Fact]
    public void Every_layer_without_access_has_its_own_error_also_in_flow_form()
    {
        var text = Document(
            "{ planning: {} }",
            "  roads: { source: city, table: t.roads }\n",
            Layer("lakes", null),
            Layer("parcels", "{ planning: map }")
        );

        ErrorAt(text, "layers.roads.access", Where(text, "{ source", "  roads:"));
        ErrorAt(text, "layers.lakes.access", Where(text, "source", "  lakes:"));
        Assert.Equal(2, ConfigurationDocument.Parse(text).Errors.Length);
    }

    /// <summary>An empty <c>access</c> must not count as missing, and never as public.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("~")]
    [InlineData("null")]
    public void An_empty_access_is_an_error(string value)
    {
        var text = Document("{ planning: {} }", Layer("roads", value), Layer("parcels", "{ planning: all }"));
        var at = value.Length == 0 ? Where(text, "\n", "    access:") : Where(text, value, "    access:");

        ErrorAt(text, "layers.roads.access", at);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("public")]
    [InlineData("[public]")]
    [InlineData("[]")]
    public void An_access_that_is_not_a_mapping_is_an_error(string value)
    {
        var text = Document("{ planning: {} }", Layer("roads", value));

        ErrorAt(text, "layers.roads.access", Where(text, value, "    access:"));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("none")]
    [InlineData("Map")]
    [InlineData("ALL")]
    [InlineData("Features")]
    [InlineData("[map, features]")]
    [InlineData("{ map: true }")]
    [InlineData("1")]
    [InlineData("~")]
    public void A_right_that_is_not_map_features_or_all_is_an_error(string value)
    {
        var text = Document("{ planning: {} }", Layer("roads", $"{{ public: map, planning: {value} }}"));

        var error = ErrorAt(text, "layers.roads.access.planning", Where(text, value, ", planning: "));

        Assert.Contains("map", error.Message, StringComparison.Ordinal);
        Assert.Contains("features", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("planing", "planning")] // a typing error
    [InlineData("Planning", "planning")] // names are compared letter by letter
    [InlineData("PLANNING", "planning")]
    [InlineData("planning", "Planning")]
    [InlineData("surveyors", "planning")]
    [InlineData("İmar", "imar")]
    public void A_client_that_clients_does_not_name_is_an_error(string used, string named)
    {
        var text = Document($"{{ {named}: {{}} }}", Layer("roads", $"{{ public: map, {used}: all }}"));

        var error = ErrorAt(text, $"layers.roads.access.{used}", Where(text, used, "access:"));

        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    /// <summary>The map is ordinal, so <c>Public</c> would be a client of that name that nobody can be.</summary>
    [Theory]
    [InlineData("Public")]
    [InlineData("PUBLIC")]
    [InlineData("pUBLIC")]
    [InlineData("publiC")]
    public void The_public_in_another_letter_case_is_an_error(string name)
    {
        var text = Document("{ planning: {} }", Layer("roads", $"{{ planning: map, {name}: all }}"));

        var error = ErrorAt(text, $"layers.roads.access.{name}", Where(text, name, "access:"));

        Assert.Contains("public", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ public: all }")]
    [InlineData("{ public: map }")]
    [InlineData("{}")]
    [InlineData("")]
    public void Access_without_clients_is_an_error(string value)
    {
        var text = Document(null, Layer("roads", value), Layer("lakes", null));

        var error = ErrorAt(text, "layers.roads.access", Where(text, "access", "  roads:"));

        Assert.Contains("clients", error.Message, StringComparison.Ordinal);
        Assert.Single(ConfigurationDocument.Parse(text).Errors);
    }

    // ---- clients ----

    [Theory]
    [InlineData("public")]
    [InlineData("Public")]
    [InlineData("PUBLIC")]
    [InlineData("pubLic")]
    public void The_reserved_name_is_no_client_in_any_letter_case(string name)
    {
        var text = Document($"{{ planning: {{}}, {name}: {{}} }}", Layer("roads", "{ planning: all }"));

        var error = ErrorAt(text, $"clients.{name}", Where(text, name, "clients:"));

        Assert.Contains("reserved", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"3d\"", "3d")]
    [InlineData("\"plan ning\"", "plan ning")]
    [InlineData("ımar", "ımar")]
    [InlineData("İmar", "İmar")]
    [InlineData("\"a.b\"", "a.b")]
    public void A_client_name_follows_the_rule_of_layer_names(string written, string name)
    {
        var text = Document($"{{ planning: {{}}, {written}: {{}} }}", Layer("roads", "{ planning: all }"));

        var error = ErrorAt(text, $"clients.{name}", Where(text, written, "clients:"));

        Assert.Contains(NameRule, error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The log masks <c>mvk1_</c> and what follows in any letter case, and <c>mapvolt key new</c> refuses such a name. A
    /// client of that name would be unreadable in every line about it.
    /// </summary>
    [Theory]
    [InlineData("mvk1_planning")]
    [InlineData("MVK1_planning")]
    [InlineData("Mvk1_x")]
    public void A_client_name_that_starts_like_a_key_is_an_error(string name)
    {
        var text = Document($"{{ planning: {{}}, {name}: {{}} }}", Layer("roads", "{ planning: all }"));

        ErrorAt(text, $"clients.{name}", Where(text, name, "clients:"));
    }

    /// <summary>An empty section counts as missing elsewhere; here it would make every layer public without a word.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("~")]
    public void Empty_clients_are_an_error(string value)
    {
        var text = Document(value, Layer("roads", null));
        text = value.Length == 0 ? text.Replace("clients: \n", "clients:\n", StringComparison.Ordinal) : text;
        var at = value.Length == 0 ? Where(text, "\n", "clients:") : Where(text, value, "clients: ");

        var error = ErrorAt(text, "clients", at);

        Assert.Contains("remove", error.Message, StringComparison.Ordinal);
        Assert.Contains("name a client", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[planning]")]
    [InlineData("planning")]
    public void Clients_that_are_not_a_mapping_are_an_error(string value)
    {
        var text = Document(value, Layer("roads", null));

        ErrorAt(text, "clients", Where(text, value, "clients: "));
    }

    [Theory]
    [InlineData("{ planning: all }", "clients.planning", "all")]
    [InlineData("{ planning: [] }", "clients.planning", "[]")]
    [InlineData("{ planning: [a] }", "clients.planning", "[a]")]
    [InlineData("{ planning: true }", "clients.planning", "true")]
    [InlineData("{ planning: 0 }", "clients.planning", "0")]
    [InlineData("{ planning: \"\" }", "clients.planning", "\"\"")]
    [InlineData("{ planning: \"~\" }", "clients.planning", "\"~\"")]
    [InlineData("{ planning: { title: x } }", "clients.planning.title", "title")]
    [InlineData("{ planning: { key_in_url: true } }", "clients.planning.key_in_url", "key_in_url")]
    [InlineData("{ planning: { speaks_for: [a] } }", "clients.planning.speaks_for", "speaks_for")]
    [InlineData("{ planning: { key: x } }", "clients.planning.key", "key")]
    public void A_client_holds_no_key_yet(string clients, string path, string marker)
    {
        var text = Document(clients, Layer("roads", "{ planning: all }"));

        ErrorAt(text, path, Where(text, marker, "clients: "));
    }

    [Fact]
    public void Clients_and_access_are_listed_where_unknown_keys_list_the_allowed_ones()
    {
        var top = ConfigurationDocument.Parse(Valid + "clinets: {}\n").Errors;
        var layer = ConfigurationDocument
            .Parse(Valid.Replace("    access: { planning", "    acess: { planning"))
            .Errors;

        Assert.Contains(top, e => e.Path == "clinets" && e.Message.Contains("clients", StringComparison.Ordinal));
        Assert.Contains(layer, e =>
            e.Path == "layers.parcels.acess" && e.Message.Contains("access", StringComparison.Ordinal)
        );
    }
}
