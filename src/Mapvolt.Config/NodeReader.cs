using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Mapvolt.Config;

/// <summary>
/// Turns YAML text into nodes with positions. It reads the events of YamlDotNet, so every part has a line and a
/// column. Anchors, aliases and tags are refused, duplicate keys are errors, size and depth are limited.
/// </summary>
internal sealed partial class NodeReader
{
    public const int MaxBytes = 4 * 1024 * 1024; // [estimate]
    public const int MaxDepth = 32; // [estimate]; the example has 8

    private readonly Parser _parser;
    private readonly ErrorList _errors;
    private Position _last = new(1, 1);

    private NodeReader(string text, ErrorList errors)
    {
        _parser = new Parser(new StringReader(text));
        _errors = errors;
    }

    private sealed class StopReading : Exception;

    /// <summary>The root node, or null when the text cannot be read at all. Errors go to <paramref name="errors"/>.</summary>
    public static Node? Read(string text, ErrorList errors)
    {
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxBytes)
        {
            errors.Add(
                new Position(1, 1),
                "",
                $"The document is {bytes:N0} bytes, more than the limit of {MaxBytes:N0} bytes. Split it up or remove what is not needed."
            );
            return null;
        }

        var reader = new NodeReader(text, errors);
        try
        {
            return reader.ReadDocument();
        }
        catch (StopReading)
        {
            return null;
        }
        catch (YamlException ex)
        {
            // Some scanner errors carry no position: then the place of the last thing that was read is the best we know.
            var at = ex.Start.Index > 0 ? Of(ex.Start) : reader._last;
            errors.Add(at, "", $"The text is not valid YAML: {SyntaxMessage(ex)}");
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // YamlDotNet 18 throws InvalidOperationException for a few broken texts. Messages of libraries are not for the owner.
            errors.Add(
                reader._last,
                "",
                "The text is not valid YAML near this place. Check quotes, brackets and indentation."
            );
            return null;
        }
    }

    private Node? ReadDocument()
    {
        Advance(); // stream start
        Advance(); // document start, or the end of an empty stream
        if (_parser.Current is StreamEnd)
        {
            _errors.Add(new Position(1, 1), "", "The document is empty. Write at least `version: 1`.");
            return null;
        }

        Advance(); // first node
        var root = ReadNode(0);
        Advance(); // document end
        if (_parser.Current is DocumentStart)
        {
            _errors.Add(
                Of(_parser.Current.Start),
                "",
                "The text holds more than one YAML document. Keep one document and remove the line with `---`."
            );
        }

        return root;
    }

    private Node ReadNode(int depth)
    {
        var current = _parser.Current ?? throw new StopReading();
        var at = Of(current.Start);
        switch (current)
        {
            case Scalar scalar:
            {
                var broken = RefuseAnchorAndTag(at, scalar.Anchor, scalar.Tag);
                var node = new ScalarNode(at, scalar.Value, scalar.Style != ScalarStyle.Plain, broken);
                Advance();
                return node;
            }
            case AnchorAlias:
                _errors.Add(at, "", "Aliases (`*name`) are not allowed. Write the value out where it is used.");
                Advance();
                return new ScalarNode(at, "", false, broken: true);
            case MappingStart mapping:
                return ReadMapping(mapping, at, depth);
            case SequenceStart sequence:
                return ReadSequence(sequence, at, depth);
            default:
                throw new StopReading();
        }
    }

    private MappingNode ReadMapping(MappingStart start, Position at, int depth)
    {
        EnterLevel(at, depth);
        RefuseAnchorAndTag(at, start.Anchor, start.Tag);
        var node = new MappingNode(at);
        var seen = new Dictionary<string, Position>(StringComparer.Ordinal);
        Advance();
        while (_parser.Current is not MappingEnd)
        {
            var key = ReadNode(depth + 1);
            var value = ReadNode(depth + 1);
            if (key is not ScalarNode scalarKey)
            {
                if (!key.Broken)
                {
                    _errors.Add(key.At, "", "A key must be a plain word, not a list or a mapping.");
                }

                continue;
            }

            if (scalarKey.Broken)
            {
                continue;
            }

            if (scalarKey.Value.Length == 0 && !scalarKey.IsQuoted)
            {
                _errors.Add(scalarKey.At, "", "A key is empty. Write a word before the colon.");
                continue;
            }

            if (seen.TryGetValue(scalarKey.Value, out var first))
            {
                _errors.Add(
                    scalarKey.At,
                    "",
                    $"The key \"{Display.Clip(scalarKey.Value)}\" appears twice (first on line {first.Line}). Keep one of them."
                );
                continue;
            }

            seen.Add(scalarKey.Value, scalarKey.At);
            node.Entries.Add(new Entry(scalarKey, value));
        }

        Advance();
        return node;
    }

    private SequenceNode ReadSequence(SequenceStart start, Position at, int depth)
    {
        EnterLevel(at, depth);
        RefuseAnchorAndTag(at, start.Anchor, start.Tag);
        var node = new SequenceNode(at);
        Advance();
        while (_parser.Current is not SequenceEnd)
        {
            node.Items.Add(ReadNode(depth + 1));
        }

        Advance();
        return node;
    }

    private void EnterLevel(Position at, int depth)
    {
        if (depth >= MaxDepth)
        {
            _errors.Add(
                at,
                "",
                $"The document is nested deeper than {MaxDepth} levels. Flatten it; no key of Mapvolt needs that much."
            );
            throw new StopReading();
        }
    }

    private bool RefuseAnchorAndTag(Position at, AnchorName anchor, TagName tag)
    {
        var broken = false;
        if (!anchor.IsEmpty)
        {
            _errors.Add(at, "", "Anchors (`&name`) are not allowed. Write the value out where it is used.");
            broken = true;
        }

        if (!tag.IsEmpty)
        {
            _errors.Add(at, "", "Tags (`!name`) are not allowed. Write the value without a tag.");
            broken = true;
        }

        return broken;
    }

    private void Advance()
    {
        if (!_parser.MoveNext())
        {
            throw new StopReading();
        }

        _last = Of(_parser.Current!.Start);
    }

    private static Position Of(Mark mark) => new((int)mark.Line, (int)mark.Column);

    // YamlDotNet messages are fixed sentences about the syntax. They start with the position, which we print anyway.
    private static string SyntaxMessage(YamlException ex)
    {
        var message = ex.Message;
        var match = PositionPrefix().Match(message);
        if (match.Success)
        {
            message = message[match.Length..];
        }

        return message.Length > 200 ? message[..200] : message;
    }

    [GeneratedRegex(@"^\(Line:[^)]*\) - \(Line:[^)]*\): ")]
    private static partial Regex PositionPrefix();
}
