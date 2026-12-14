using System.Globalization;
using System.Text.RegularExpressions;
using Mapvolt.Acceptance.Tests.Support;

namespace Mapvolt.Acceptance.Tests;

/// <summary>
/// Criterion 4: a document with errors ends the program with exit code 1, and every error is listed with its line and
/// column, all at once. The built program runs, because the exit code is part of the contract. No database is needed:
/// the connection leads to a closed port.
/// </summary>
[Trait("Criterion", "4")]
public sealed class Criterion04_DocumentErrorTests
{
    private const string Secret = "geheim-4711";

    private static readonly Dictionary<string, string> Environment = new()
    {
        ["CITY_DB"] = $"Host=127.0.0.1;Port=1;Username=nobody;Password={Secret}",
    };

    /// <summary>Kind, right text, wrong text, the wrong word, and for a wrong value its key: an error may point to either.</summary>
    public static TheoryData<string, string, string, string, string?> Mistakes =>
        new()
        {
            { "unknown key", "title: Parcels", "titel: Parcels", "titel", null },
            { "unknown key of the server", "{ title: City }", "{ titles: City }", "titles", null },
            { "wrong type", "opacity: 0.8", "opacity: high", "high", "opacity" },
            { "value outside its range", "opacity: 0.8", "opacity: 1.8", "1.8", "opacity" },
            { "unknown source", "source: city", "source: twon", "twon", "source" },
            { "unknown operator", "{ gte: 5 }", "{ above: 5 }", "above", "area" },
            { "colour that is none", "\"#b08060\"", "\"#b0806\"", "#b0806", "fill" },
            { "layer name that is not allowed", "  parcels:", "  2parcels:", "2parcels", null },
        };

    private const string Good = """
        version: 1
        server: { title: City }
        sources:
          city: { type: postgis, connection: "env:CITY_DB" }

        layers:
          parcels:
            title: Parcels
            source: city
            table: cadastre.parcels
            styles:
              default:
                opacity: 0.8
                rules:
                  - when: { area: { gte: 5 } }
                    fill: "#b08060"
        """;

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task A_mistake_is_reported_with_line_and_column(
        string kind,
        string right,
        string wrong,
        string word,
        string? key
    )
    {
        var document = Good.Replace(right, wrong, StringComparison.Ordinal);
        Assert.NotEqual(Good, document);

        var result = await ServerProcess.ServeAsync(document, Environment);

        AssertRefused(result, kind);
        AssertListed(result.Output, document, word, key);
    }

    [Fact]
    public async Task A_password_in_the_document_is_refused_and_not_repeated()
    {
        var document = Good.Replace("env:CITY_DB", "Host=db;Username=u;Password=hunter2", StringComparison.Ordinal);

        var result = await ServerProcess.ServeAsync(document, Environment);

        AssertRefused(result, "password in the document");
        AssertListed(result.Output, document, "Host=db", "connection", mentions: "env:");
        Assert.DoesNotContain("hunter2", result.Output, StringComparison.Ordinal);
    }

    /// <summary>Section 1.2, "version": the text has both numbers.</summary>
    [Fact]
    public async Task A_document_of_a_newer_format_is_refused_with_both_numbers()
    {
        var document = Good.Replace("version: 1", "version: 7", StringComparison.Ordinal);

        var result = await ServerProcess.ServeAsync(document, Environment);

        AssertRefused(result, "higher version");
        var line = Line(result.Output, document, "7", "version");
        var place = $"{Location(document, "7")}|{Location(document, "version")}";
        var text = Regex.Replace(line, place, "");
        Assert.Matches(@"\b7\b", text);
        Assert.Matches(@"\b1\b", text);
    }

    [Fact]
    public async Task All_mistakes_are_listed_at_once()
    {
        var document = Good.Replace("title: Parcels", "titel: Parcels", StringComparison.Ordinal)
            .Replace("opacity: 0.8", "opacity: high", StringComparison.Ordinal)
            .Replace("source: city", "source: twon", StringComparison.Ordinal)
            .Replace("gte: 5", "above: 5", StringComparison.Ordinal)
            .Replace("#b08060", "#b0806", StringComparison.Ordinal);

        var result = await ServerProcess.ServeAsync(document, Environment);

        AssertRefused(result, "five mistakes");
        AssertListed(result.Output, document, "titel", null);
        AssertListed(result.Output, document, "high", "opacity");
        AssertListed(result.Output, document, "twon", "source");
        AssertListed(result.Output, document, "above", "area");
        AssertListed(result.Output, document, "#b0806", "fill");
    }

    [Fact]
    public async Task A_file_that_is_not_yaml_is_refused_without_a_stack_trace()
    {
        var result = await ServerProcess.ServeAsync("version: 1\nlayers: { parcels: [\n", Environment);

        AssertRefused(result, "not YAML");
    }

    private static void AssertRefused(ServerProcess result, string kind)
    {
        Assert.True(
            result.ExitCode == 1,
            $"Document with '{kind}': expected exit code 1, got "
                + $"{(result.ExitCode is { } code ? code.ToString(CultureInfo.InvariantCulture) : "a server that runs")}.\n"
                + result.Output
        );
        Assert.DoesNotMatch(@"\n\s+at \S+\(", result.Output);
        Assert.DoesNotContain(Secret, result.Output, StringComparison.Ordinal);
    }

    private static void AssertListed(
        string output,
        string document,
        string wrong,
        string? key,
        string? mentions = null
    ) =>
        Assert.Contains(mentions ?? wrong.TrimStart('#'), Line(output, document, wrong, key), StringComparison.Ordinal);

    /// <summary>The line of the output that names the place of the mistake. Lines and columns count from 1.</summary>
    private static string Line(string output, string document, string wrong, string? key)
    {
        // A value in quotes begins at the quote, so the column before it is right as well.
        var places = new List<string> { Location(document, wrong), Location(document, wrong, -1) };
        if (key is not null)
        {
            places.Add(Location(document, key, before: wrong));
        }
        var found = output.Split('\n').FirstOrDefault(line => places.Any(place => Regex.IsMatch(line, place)));
        Assert.True(found is not null, $"No line of the output names the place of '{wrong}' ({places[0]}):\n{output}");
        return found!;
    }

    /// <summary>A pattern for "line, something short, column" at the place of a text.</summary>
    private static string Location(string document, string text, int shift = 0, string? before = null)
    {
        var at = before is null
            ? document.IndexOf(text, StringComparison.Ordinal)
            : document.LastIndexOf(text, document.IndexOf(before, StringComparison.Ordinal), StringComparison.Ordinal);
        var line = document[..at].Count(c => c == '\n') + 1;
        var column = at - (document.LastIndexOf('\n', Math.Max(at - 1, 0)) + 1) + 1 + shift;
        return string.Create(CultureInfo.InvariantCulture, $@"(?<!\d){line}\D{{1,12}}{column}(?!\d)");
    }
}
