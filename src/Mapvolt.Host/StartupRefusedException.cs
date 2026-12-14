using System.Collections.Immutable;

namespace Mapvolt.Host;

/// <summary>
/// The server cannot start with this document. Every line is shown to the user as it is, on the error stream,
/// and the process ends with exit code 1. Thrown before a port is opened.
/// </summary>
internal sealed class StartupRefusedException(ImmutableArray<string> lines)
    : Exception(string.Join(Environment.NewLine, lines))
{
    public ImmutableArray<string> Lines { get; } = lines;
}
