namespace Mapvolt.Config;

/// <summary>A part of the document with its position. <c>Broken</c>: an error was reported already, say no more.</summary>
internal abstract class Node(Position at, bool broken)
{
    public Position At { get; } = at;
    public bool Broken { get; } = broken;
}

internal sealed class ScalarNode(Position at, string value, bool quoted, bool broken = false) : Node(at, broken)
{
    public string Value { get; } = value;

    /// <summary>Quoted or block text: always a string, whatever it looks like.</summary>
    public bool IsQuoted { get; } = quoted;
}

internal readonly record struct Entry(ScalarNode Key, Node Value);

internal sealed class MappingNode(Position at) : Node(at, false)
{
    public List<Entry> Entries { get; } = [];
}

internal sealed class SequenceNode(Position at) : Node(at, false)
{
    public List<Node> Items { get; } = [];
}
