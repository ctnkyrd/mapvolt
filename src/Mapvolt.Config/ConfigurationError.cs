using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Mapvolt.Config;

/// <summary>
/// A problem in the configuration document. The text names the key and says what is allowed. It never contains
/// the value of a connection, so it may be shown to anyone.
/// </summary>
/// <param name="Line">Line in the document, counted from 1.</param>
/// <param name="Column">Column in the document, counted from 1.</param>
/// <param name="Path">The key, for example <c>layers.roads.styles.default.rules[1].stroke.width</c>. Empty for the whole document.</param>
/// <param name="Message">The whole text, starting with the path.</param>
public sealed record ConfigurationError(int Line, int Column, string Path, string Message)
{
    public override string ToString() => $"line {Line}, column {Column}: {Message}";
}

/// <summary>The document, or the errors that stop it. Never both.</summary>
public sealed record ParseResult(ConfigurationDocument? Document, ImmutableArray<ConfigurationError> Errors)
{
    [MemberNotNullWhen(true, nameof(Document))]
    public bool IsValid => Document is not null;
}
