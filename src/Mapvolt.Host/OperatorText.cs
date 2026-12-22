namespace Mapvolt.Host;

/// <summary>
/// A part of a line that the operator or this program wrote and that is shown as it is: a path, or the place in a
/// document (path, line and column). No value of a connection is hidden in it, or a database called <c>mapvolt</c>
/// would turn <c>/etc/mapvolt/mapvolt.yaml</c> into <c>/etc/***/***.yaml</c>. Keys are masked all the same. As an
/// argument of a log message it must stand before every text of others, and one line has one.
/// <para>Never make one of a text that a document, a database or a driver wrote.</para>
/// </summary>
internal sealed class OperatorText(string text)
{
    public override string ToString() => text;
}
