using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>Writes drafts for the tests and reads them back with the reader of the server.</summary>
internal static class DraftReader
{
    public const string Connection = "env:CITY_DB";

    /// <summary>43 characters as in an access key. Made when the tests run, so that no key stands in this file.</summary>
    public static readonly string Body = "x" + Convert.ToHexString(SHA256.HashData("a draft"u8))[..42];

    public static readonly string AccessKey = "mvk1_" + Body;

    /// <summary>A layer with nothing but a source and a table: what a draft does not say must be as here.</summary>
    private static readonly ConfigurationDocument _plain = ConfigurationDocument
        .Parse("version: 1\nsources: {a: {type: postgis, connection: env:A}}\nlayers: {a: {source: a, table: a}}")
        .Document!;

    public static DraftLayer Layer(string schema, string table, params string[] notes) =>
        new(schema, table, "geom", null, GeometryKind.Line, [.. notes]);

    public static string? Write(params DraftLayer[] layers) => Draft.Write(Connection, ["A header"], [.. layers], []);

    public static string[] Names(params DraftLayer[] layers) =>
        [.. Read(Write(layers), layers).Layers.Select(l => l.Name)];

    /// <summary>
    /// The document behind a draft. It must hold these layers with the default style, one source, and nothing else;
    /// and the raw text must hold no sign that ends a line or is invisible, and nothing of the form of a key.
    /// </summary>
    public static ConfigurationDocument Read(
        string? text,
        IReadOnlyList<DraftLayer> layers,
        string context = "",
        string connection = Connection
    )
    {
        Assert.NotNull(text);
        CheckSigns(text, context);
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, $"{string.Join("\n", result.Errors)}\n{context}");
        var document = result.Document;

        var source = Assert.Single(document.Sources);
        Assert.Equal(new SourceDefinition(source.Name, connection, GeometryEncoding.Twkb, 1.1), source);
        Assert.Equal(_plain.Server, document.Server);
        Assert.Empty(document.Model.Clients);
        Assert.Equal(layers.Count, document.Layers.Length);
        foreach (var (meant, layer) in layers.Zip(document.Model.Layers))
        {
            var expected = _plain.Layers[0] with
            {
                Name = layer.Definition.Name,
                Title = meant.Table,
                Source = source.Name,
                Table = $"{meant.Schema}.{meant.Table}",
                Geometry = meant.Geometry,
                Srid = meant.Srid,
            };
            Assert.True(expected == layer.Definition, $"{expected}\nbecame\n{layer.Definition}\n{context}");
            var style = Assert.Single(layer.Styles);
            Assert.True(style is { Name: "default", Opacity: 1, Rules: [{ When: null, FromScale: 0 }] }, context);
        }

        return document;
    }

    private static void CheckSigns(string text, string context)
    {
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        for (var i = 0; i < text.Length; i++)
        {
            var code = char.IsSurrogatePair(text, i) ? char.ConvertToUtf32(text, i++) : text[i];
            Assert.False(IsHidden(code) && code != '\n', $"Raw U+{code:X4} before {i + 1}. {context}");
        }

        Assert.DoesNotMatch("[mM][vV][kK]1_[A-Za-z0-9_-]{43}", text);
    }

    /// <summary>
    /// A sign that nobody sees, or that ends or turns a line. The categories stand in this order: space, line, paragraph,
    /// control, format, surrogate, private use. The numbers are letters and marks that are drawn as nothing.
    /// </summary>
    public static bool IsHidden(int code) =>
        code != ' '
        && (
            CharUnicodeInfo.GetUnicodeCategory(code)
                is (>= UnicodeCategory.SpaceSeparator and <= UnicodeCategory.PrivateUse)
                    or UnicodeCategory.OtherNotAssigned
            || code is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180D) or 0x180F or 0x2800
            || code is 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF)
            || code is 0x13441 or 0x13442 or 0x16FE4 or 0x1D159
        );

    /// <summary>
    /// What a document can hold, by the rules of the document and not by our own reader: 1 to 63 bytes, no control
    /// character, no half of a surrogate pair, no key, and in schema and table no dot and no quote in front.
    /// </summary>
    public static bool CanHold(string schema, string table, string geometry)
    {
        string[] parts = [schema, table, geometry];
        return !(
            parts.Any(p => Encoding.UTF8.GetByteCount(p) is 0 or > 63 || p.Any(char.IsControl))
            || parts.Any(p => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(p)) != p) // UTF-8 has no half of a pair
            || (schema + table).Contains('.')
            || schema.StartsWith('"')
            || table.StartsWith('"')
            || KeyForm.Find($"{schema} {table} {geometry}").Any()
        );
    }

    /// <summary>A text for an error message: everything outside of ASCII as \uXXXX.</summary>
    public static string Show(string text) =>
        string.Concat(text.Select(c => c is >= ' ' and < '\u007f' ? $"{c}" : $"\\u{(int)c:X4}"));
}
