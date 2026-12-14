using System.Globalization;
using System.Text.RegularExpressions;

namespace Mapvolt.Config;

internal enum ScalarKind
{
    Null,
    Bool,
    Int,
    Float,
    Text,
}

/// <summary>
/// The type of a scalar, by the rules of the YAML 1.2 core schema: <c>true</c> and <c>false</c> are booleans, but
/// <c>yes</c> and <c>on</c> are text. A quoted scalar is always text.
/// </summary>
internal static partial class Scalars
{
    public static ScalarKind Classify(ScalarNode node, out bool boolean, out long integer, out double number)
    {
        boolean = false;
        integer = 0;
        number = 0;
        if (node.IsQuoted)
        {
            return ScalarKind.Text;
        }

        var text = node.Value;
        if (text is "" or "~" or "null" or "Null" or "NULL")
        {
            return ScalarKind.Null;
        }

        if (text is "true" or "True" or "TRUE")
        {
            boolean = true;
            return ScalarKind.Bool;
        }

        if (text is "false" or "False" or "FALSE")
        {
            return ScalarKind.Bool;
        }

        if (IntegerPattern().IsMatch(text))
        {
            if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out integer))
            {
                number = integer;
                return ScalarKind.Int;
            }
        }

        if (
            (IntegerPattern().IsMatch(text) || FloatPattern().IsMatch(text))
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            && double.IsFinite(number)
        )
        {
            number = number == 0 ? 0 : number; // -0.0 is 0: the sign of a zero means nothing in a document
            return ScalarKind.Float;
        }

        return ScalarKind.Text;
    }

    [GeneratedRegex(@"^[-+]?[0-9]+\z")]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z")]
    private static partial Regex FloatPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_-]*\z")]
    public static partial Regex NamePattern();

    [GeneratedRegex(@"^#([0-9a-fA-F]{6}|[0-9a-fA-F]{8})\z")]
    public static partial Regex ColourPattern();

    [GeneratedRegex(@"^([0-9]{1,9})(ms|s|m|h|d)\z")]
    public static partial Regex DurationPattern();

    [GeneratedRegex(@"^([0-9]{1,12})(B|KB|MB|GB)?\z", RegexOptions.IgnoreCase)]
    public static partial Regex SizePattern();
}
