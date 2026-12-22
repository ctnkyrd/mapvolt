using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>A table or view that becomes a layer of a draft. <c>Notes</c> are the comment lines of the layer.</summary>
public sealed record DraftLayer(
    string Schema,
    string Table,
    string Geometry,
    int? Srid,
    GeometryKind? Kind,
    ImmutableArray<string> Notes
);

/// <summary>
/// A block of comments after the layers. Each text is one line: first the heading, then the items, which stand two
/// spaces further in.
/// </summary>
public sealed record DraftSection(ImmutableArray<string> Heading, ImmutableArray<string> Items);

/// <summary>
/// Writes a draft of a configuration document from the names in a database. Others may choose those names, so every
/// value goes through <c>Value</c> and every comment line through <c>Comment</c>, and the result is read back. The
/// words of the comments come from the caller.
/// </summary>
public static partial class Draft
{
    /// <summary>
    /// A reference to a connection, as <c>env:NAME</c> or <c>file:/path</c>, that holds no access key. The variable
    /// names the source as well, and a name in YAML has at most 1,024 characters.
    /// </summary>
    public static bool IsReference(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return HasReferenceForm(text) && (text[0] == 'f' || text.Length <= 4 + 1024) && !KeyForm.Find(text).Any();
    }

    /// <summary>The form of a reference. The reader of the document reports a key on its own.</summary>
    internal static bool HasReferenceForm(string text) =>
        (text.StartsWith("env:", StringComparison.Ordinal) && EnvironmentName().IsMatch(text.AsSpan(4)))
        || (text.StartsWith("file:/", StringComparison.Ordinal) && text.Length > 6 && !text.Any(char.IsControl));

    /// <summary>True if a layer of a document can name this table and this geometry column.</summary>
    public static bool CanHold(string schema, string table, string geometry)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(geometry);
        if (StartsWithQuote(schema, table))
        {
            return false;
        }

        ImmutableArray<DraftLayer> one = [new(schema, table, geometry, null, null, [])];
        var names = LayerNames(one);
        return ReadsBack(Render("env:A", [], one, names, []), "env:A", one, names);
    }

    /// <summary>
    /// The draft, with LF line ends. Null: it is larger than the server reads. Throws for a connection that is not a
    /// reference, for a name that <see cref="CanHold"/> refuses, and if the text does not read back as meant.
    /// </summary>
    public static string? Write(
        string connection,
        ImmutableArray<string> header,
        ImmutableArray<DraftLayer> layers,
        ImmutableArray<DraftSection> leftOut
    )
    {
        if (!IsReference(connection))
        {
            throw new ArgumentException("The connection is not a reference. It is not shown.", nameof(connection));
        }

        if (layers.Any(l => StartsWithQuote(l.Schema, l.Table)))
        {
            throw new ArgumentException("A schema or table starts with a double quote.", nameof(layers));
        }

        var names = LayerNames(layers);
        var text = Render(connection, header, layers, names, leftOut);
        if (Encoding.UTF8.GetByteCount(text) > NodeReader.MaxBytes)
        {
            return null;
        }

        return ReadsBack(text, connection, layers, names)
            ? text
            : throw new InvalidOperationException("The draft does not read back as it was meant.");
    }

    /// <summary>
    /// One line as it may be shown: a sign that nobody sees, or that ends or turns a line, stands as its number, and
    /// an access key is hidden.
    /// </summary>
    public static string Visible(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return KeyForm.Mask(Escape(text, quoted: false));
    }

    /// <summary>
    /// The name of the source of a draft, as it stands in the text: the variable of the reference in lower case, or
    /// <c>database</c> for a file, in quotes where YAML needs them.
    /// </summary>
    public static string SourceName(string connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // Only ASCII letters, digits and _ are left in the variable of a reference.
        var variable = connection.StartsWith("env:", StringComparison.Ordinal) ? connection[4..] : "database";
        return Value(variable.ToLowerInvariant());
    }

    // The reader takes "a".b, but a source reads the table as SQL does and would look for a.b.
    private static bool StartsWithQuote(string schema, string table) => schema.StartsWith('"') || table.StartsWith('"');

    private static string Render(
        string connection,
        ImmutableArray<string> header,
        ImmutableArray<DraftLayer> layers,
        string[] names,
        ImmutableArray<DraftSection> leftOut
    )
    {
        var text = new StringBuilder();
        foreach (var line in header)
        {
            Comment(text, "", line);
        }

        var source = SourceName(connection);
        text.Append(header.IsEmpty ? "" : "\n").Append("version: 1\n\nsources:\n");
        text.Append("  ").Append(source).Append(": { type: postgis, connection: ").Append(Value(connection));
        text.Append(" }\n\nlayers:\n");

        // Unlike the rule of the server, only three layers count, so one more table recolours few others.
        Span<Rgba> before = stackalloc Rgba[3];
        for (var i = 0; i < layers.Length; i++)
        {
            var colour = DefaultStyle.Choose(names[i], before);
            before[i % before.Length] = colour;
            Layer(text, names[i], source, layers[i], DefaultStyle.Create(colour, layers[i].Kind).Rules[0]);
        }

        foreach (var section in leftOut)
        {
            text.Append('\n');
            foreach (var line in section.Heading)
            {
                Comment(text, "", line);
            }

            foreach (var item in section.Items)
            {
                Comment(text, "", "  " + item);
            }
        }

        return text.ToString();
    }

    private static void Layer(StringBuilder text, string name, string source, DraftLayer layer, CompiledRule rule)
    {
        text.Append("  ").Append(Value(name)).Append(":\n");
        foreach (var note in layer.Notes)
        {
            Comment(text, "    ", note);
        }

        text.Append("    title: ").Append(Value(layer.Table)).Append('\n');
        text.Append("    source: ").Append(source).Append('\n');
        text.Append("    table: ").Append(Value($"{layer.Schema}.{layer.Table}")).Append('\n');
        text.Append("    geometry: ").Append(Value(layer.Geometry)).Append('\n');
        if (layer.Srid is { } srid)
        {
            text.Append(CultureInfo.InvariantCulture, $"    srid: {srid}\n");
        }

        text.Append("    styles:\n      default:\n        rules:\n");
        var start = "          - ";
        void Part(string part)
        {
            text.Append(start).Append(part).Append('\n');
            start = "            ";
        }

        if (rule.Fill is { } fill)
        {
            Part($"fill: {Colour(fill)}");
        }

        if (rule.Line is { } line)
        {
            var width = line.Width.ToString(CultureInfo.InvariantCulture);
            Part($"stroke: {{ color: {Colour(line.Color)}, width: {width} }}");
        }

        if (rule.Symbol is { Fill: { } dot } symbol)
        {
            var size = symbol.Size.ToString(CultureInfo.InvariantCulture);
            Part($"symbol: {{ shape: circle, size: {size}, fill: {Colour(dot)} }}");
        }
    }

    private static string Colour(Rgba c) => $"\"#{c.R:x2}{c.G:x2}{c.B:x2}\"";

    /// <summary>The only way of a value into the text: plain if no reader can take it for more than a name.</summary>
    private static string Value(string value) =>
        Scalars.NamePattern().IsMatch(value) && !YamlWord().IsMatch(value)
            ? value
            : $"\"{Escape(value, quoted: true)}\"";

    /// <summary>The only way of a comment into the text. A text never leaves its line.</summary>
    private static void Comment(StringBuilder text, string indent, string comment) =>
        text.Append(indent).Append("# ").Append(Visible(comment)).Append('\n');

    private static string Escape(string text, bool quoted)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var code = char.IsSurrogatePair(text, i) ? char.ConvertToUtf32(text, i++) : text[i];
            if (IsHidden(code))
            {
                result.Append(code > 0xFFFF ? @"\U" : @"\u");
                result.Append(code.ToString(code > 0xFFFF ? "X8" : "X4", CultureInfo.InvariantCulture));
                continue;
            }

            if (quoted && code is '"' or '\\')
            {
                result.Append('\\');
            }

            if (code > 0xFFFF)
            {
                result.Append(char.ConvertFromUtf32(code));
            }
            else
            {
                result.Append((char)code);
            }
        }

        return result.ToString();
    }

    // Spaces but U+0020, line ends, controls, format signs and unassigned numbers; then letters and marks drawn as
    // nothing.
    private static bool IsHidden(int code) =>
        code != ' '
        && (
            CharUnicodeInfo.GetUnicodeCategory(code)
                is (>= UnicodeCategory.SpaceSeparator and <= UnicodeCategory.PrivateUse)
                    or UnicodeCategory.OtherNotAssigned
            || code is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180D) or 0x180F or 0x2800
            || code is 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or 0x13441 or 0x13442 or 0x16FE4 or 0x1D159
            || code is >= 0xE0100 and <= 0xE01EF
        );

    /// <summary>What a layer is when a document gives only its source and table.</summary>
    private static readonly ConfigurationDocument _plain = ConfigurationDocument
        .Parse("version: 1\nsources: {a: {type: postgis, connection: env:A}}\nlayers: {a: {source: a, table: a}}")
        .Document!;

    /// <summary>The last check: the reader of the server must find exactly what was meant, and nothing more.</summary>
    internal static bool ReadsBack(
        string text,
        string connection,
        ImmutableArray<DraftLayer> layers,
        ReadOnlySpan<string> names
    )
    {
        var document = ConfigurationDocument.Parse(text).Document;
        if (
            document is null
            || document.Sources is not [var source]
            || source != _plain.Sources[0] with { Name = source.Name, Connection = connection }
            || document.Server != _plain.Server
            || !document.Model.Clients.IsEmpty
            || document.Model.Layers.Length != layers.Length
        )
        {
            return false;
        }

        for (var i = 0; i < layers.Length; i++)
        {
            var (meant, found) = (layers[i], document.Model.Layers[i]);
            // Arrays and rights are equal only if both are empty, which is what a draft has.
            var expected = _plain.Layers[0] with
            {
                Name = names[i],
                Title = meant.Table,
                Source = source.Name,
                Table = $"{meant.Schema}.{meant.Table}",
                Geometry = meant.Geometry,
                Srid = meant.Srid,
            };
            if (
                found.Definition != expected
                || found.Styles is not [{ Opacity: 1, Rules: [{ When: null, FromScale: 0 } rule] }]
                || !double.IsPositiveInfinity(rule.ToScale)
            )
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvironmentName();

    // Some reader takes these for a value and not for a name. The letters are written out: see KeyForm.
    [GeneratedRegex(
        @"^([nN][uU][lL][lL]|[tT][rR][uU][eE]|[fF][aA][lL][sS][eE]|[yY][eE][sS]|[nN][oO]|[oO][nN]|[oO][fF][fF]|[yYnN])\z"
    )]
    private static partial Regex YamlWord();
}
