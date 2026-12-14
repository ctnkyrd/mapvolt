using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Mapvolt.Config.Tests;

/// <summary>One line of the text: its sign, its subject, and what is said about it.</summary>
internal sealed record Statement(char Sign, string Subject, string Rest);

/// <summary>Small documents for the tests of the comparison, and a reader for the text it writes.</summary>
internal static partial class ComparisonDocs
{
    public const string Head = "version: 1\nsources:\n  city: { type: postgis, connection: \"env:CITY_DB\" }\n";

    public static ConfigurationDocument Parse(string text)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, string.Join("\n", result.Errors) + "\n" + text);
        return result.Document;
    }

    public static ImmutableArray<DocumentChange> Compare(string before, string after) =>
        DocumentComparison.Compare(Parse(before), Parse(after));

    /// <summary>The text as an operator sees it. A line break at the very end means nothing here.</summary>
    public static string Describe(string before, string after, int maxLines = 100)
    {
        var (a, b) = (Parse(before), Parse(after));
        return DocumentComparison
            .Describe(DocumentComparison.Compare(a, b), DocumentComparison.UnchangedLayers(a, b), maxLines)
            .TrimEnd('\n');
    }

    /// <summary>A document with one source and these layers. The body of a layer is in flow style, without braces.</summary>
    public static string Layers(params (string Name, string Body)[] layers) =>
        Head + "layers:\n" + string.Concat(layers.Select(l => $"  {l.Name}: {{ source: city, {l.Body} }}\n"));

    /// <summary>A document with one layer "a" that has one style "default" with these rules.</summary>
    public static string Rules(params string[] rules) =>
        Layers(("a", $"table: t, styles: {{ default: {{ rules: [{string.Join(", ", rules)}] }} }}"));

    /// <summary>The lines about the changes: everything before the first empty line.</summary>
    public static string[] Body(string text) => [.. text.Split('\n').TakeWhile(l => l.Length > 0)];

    /// <summary>The lines about the changes, taken apart. Every line has a sign, a subject and two spaces or more.</summary>
    public static List<Statement> Statements(string text)
    {
        var result = new List<Statement>();
        foreach (var line in Body(text).Where(l => !l.StartsWith("  ... and ", StringComparison.Ordinal)))
        {
            var match = ChangeLine().Match(line);
            Assert.True(match.Success, $"no sign, no subject or not two spaces after it: \"{line}\" in\n{text}");
            result.Add(
                new Statement(match.Groups["sign"].Value[0], match.Groups["subject"].Value, match.Groups["rest"].Value)
            );
        }

        return result;
    }

    /// <summary>The line that says how many lines were left out, or null.</summary>
    public static string? More(string text) =>
        Body(text).SingleOrDefault(l => l.StartsWith("  ... and ", StringComparison.Ordinal));

    [GeneratedRegex(
        @"^  (?<sign>[~+-]) (?<subject>source [A-Za-z0-9_-]+|layer (?:server|source|layers)|[A-Za-z0-9_-]+) {2,}(?<rest>\S.*)$"
    )]
    private static partial Regex ChangeLine();
}
