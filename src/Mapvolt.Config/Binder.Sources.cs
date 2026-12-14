using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Config;

internal sealed partial class Binder
{
    private const string SecretAdvice =
        "Connection details never belong in the document. Put them in an environment variable and write `connection: env:NAME`.";

    private (ImmutableArray<SourceDefinition> Sources, ImmutableArray<Position> Positions) BindSources(Section section)
    {
        var result = ImmutableArray.CreateBuilder<SourceDefinition>();
        var positions = ImmutableArray.CreateBuilder<Position>();
        foreach (var entry in section.Entries)
        {
            var name = entry.Key.Value;
            var path = $"sources.{Display.Clip(name)}";
            var nameOk = CheckName(entry.Key, path, "source");
            if (
                Open(entry.Value, path, ["type", "connection", "transfer", "random_page_cost"], SecretAdvice)
                is not { } source
            )
            {
                continue;
            }

            if (source.Get("type") is not { } type)
            {
                errors.Add(
                    entry.Value.At,
                    source.PathOf("type"),
                    $"{source.PathOf("type")}: missing. Write `type: postgis`."
                );
            }
            else
            {
                ReadEnum(type, source.PathOf("type"), [("postgis", 0)]);
            }

            var connection = source.Get("connection") is { } node
                ? ReadConnection(node, source.PathOf("connection"))
                : MissingConnection(entry.Value.At, source.PathOf("connection"));
            var transfer = GeometryEncoding.Twkb;
            if (source.Get("transfer") is { } transferNode)
            {
                transfer = ReadEnum(
                    transferNode,
                    source.PathOf("transfer"),
                    [("twkb", GeometryEncoding.Twkb), ("wkb", GeometryEncoding.Wkb)]
                ) ?? transfer;
            }

            var cost = 1.1;
            if (source.Get("random_page_cost") is { } costNode)
            {
                cost = ReadNumber(
                    costNode,
                    source.PathOf("random_page_cost"),
                    0,
                    true,
                    100,
                    "the planner cost of a random page"
                ) ?? cost;
            }

            if (nameOk && connection is not null)
            {
                result.Add(new SourceDefinition(name, connection, transfer, cost));
                positions.Add(entry.Key.At);
            }
        }

        return (result.ToImmutable(), positions.ToImmutable());
    }

    private string? MissingConnection(Position at, string path)
    {
        errors.Add(
            at,
            path,
            $"{path}: missing. Write `connection: env:NAME` or `connection: file:/path`. {SecretAdvice}"
        );
        return null;
    }

    /// <summary>
    /// A reference, never a connection. The value is never repeated in an error, because it may be a password.
    /// </summary>
    private string? ReadConnection(Node node, string path)
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is ScalarNode scalar)
        {
            var text = scalar.Value;
            if (text.StartsWith("env:", StringComparison.Ordinal) && EnvironmentName().IsMatch(text.AsSpan(4)))
            {
                return text;
            }

            if (text.StartsWith("file:/", StringComparison.Ordinal) && text.Length > 6 && !text.Any(char.IsControl))
            {
                return text;
            }
        }

        errors.Add(
            node.At,
            path,
            $"{path}: the value (not shown, because it may be a password) is not a reference. "
                + "Write env:NAME to read the connection from the environment variable NAME, or file:/path to read it from a file. "
                + SecretAdvice
        );
        return null;
    }

    private bool CheckName(ScalarNode key, string path, string what)
    {
        if (Scalars.NamePattern().IsMatch(key.Value))
        {
            return true;
        }

        errors.Add(
            key.At,
            path,
            $"{path}: {Display.Show(key.Value)} is not a valid {what} name. "
                + "Start with a letter or underscore, then use letters A to Z, digits, underscore or hyphen: [A-Za-z_][A-Za-z0-9_-]*."
        );
        return false;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvironmentName();
}
