using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>
/// A text that depends on the content of the checked model only: not on comments, quoting, spacing or the order of
/// keys inside a mapping. Strings carry their length, so no two different models give the same text.
/// </summary>
internal sealed class Canonical
{
    private readonly StringBuilder _text = new();

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public override string ToString() => _text.ToString();

    public Canonical Tag(string tag)
    {
        _text.Append('<').Append(tag).Append('>');
        return this;
    }

    public Canonical Str(string? value)
    {
        if (value is null)
        {
            _text.Append("~;");
        }
        else
        {
            _text
                .Append('s')
                .Append(value.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(value)
                .Append(';');
        }

        return this;
    }

    public Canonical Real(double value)
    {
        _text.Append('n').Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        return this;
    }

    public Canonical Int(long? value)
    {
        _text.Append('i').Append(value?.ToString(CultureInfo.InvariantCulture) ?? "~").Append(';');
        return this;
    }

    public Canonical Colour(Rgba? value)
    {
        _text.Append(value is { } c ? $"c{c.R:x2}{c.G:x2}{c.B:x2}{c.A:x2};" : "c~;");
        return this;
    }

    public Canonical Raw(string text)
    {
        _text.Append(text);
        return this;
    }

    // ---- filters ----

    /// <summary>One condition. The values of a list are sorted: the order of the list means nothing.</summary>
    public static string Filter(RowFilter filter) =>
        filter switch
        {
            AllOf all => "all(" + string.Join("", all.Items.Select(Filter)) + ")",
            Compare compare => new Canonical()
                .Tag("cmp")
                .Str(compare.Column)
                .Int((long)compare.Operator)
                .Raw(Value(compare.Value))
                .ToString(),
            AnyOf any => new Canonical()
                .Tag("any")
                .Str(any.Column)
                .Raw(string.Concat(any.Values.Select(Value).Order(StringComparer.Ordinal)))
                .ToString(),
            IsNull isNull => new Canonical().Tag("null").Str(isNull.Column).ToString(),
            _ => throw new ArgumentOutOfRangeException(nameof(filter)),
        };

    private static string Value(object value) =>
        value switch
        {
            string text => new Canonical().Raw("t").Str(text).ToString(),
            long integer => new Canonical().Raw("l").Int(integer).ToString(),
            double number => new Canonical().Raw("d").Real(number).ToString(),
            bool boolean => boolean ? "b1;" : "b0;",
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    // ---- the document ----

    public static string Style(StyleModel style)
    {
        var c = new Canonical().Tag("style").Str(style.Name).Real(style.Opacity);
        foreach (var rule in style.Rules)
        {
            c.Raw(Rule(rule));
        }

        return c.ToString();
    }

    public static string Rule(RuleModel rule)
    {
        var c = new Canonical()
            .Tag("rule")
            .Str(rule.When is null ? null : Filter(rule.When))
            .Real(rule.FromScale)
            .Real(rule.ToScale)
            .Colour(rule.Fill)
            .Raw(Line(rule.Line));
        if (rule.Symbol is { } symbol)
        {
            c.Tag("symbol").Int((long)symbol.Shape).Real(symbol.Size).Colour(symbol.Fill).Raw(Line(symbol.Outline));
        }

        return c.ToString();
    }

    public static string Line(Stroke? stroke) =>
        stroke is null
            ? "line~;"
            : new Canonical()
                .Tag("line")
                .Colour(stroke.Color)
                .Real(stroke.Width)
                .Raw(string.Concat(stroke.Dash.Select(d => new Canonical().Real(d).ToString())))
                .Tag("casing")
                .Colour(stroke.CasingColor)
                .Real(stroke.CasingWidth)
                .ToString();

    public static string Source(SourceDefinition source) =>
        new Canonical()
            .Tag("source")
            .Str(source.Name)
            .Str(source.Connection)
            .Int((long)source.Transfer)
            .Real(source.RandomPageCost)
            .ToString();

    public static string Layer(LayerDefinition d, ImmutableArray<StyleModel> styles)
    {
        var c = new Canonical()
            .Tag("layer")
            .Str(d.Name)
            .Str(d.Title)
            .Str(d.Abstract)
            .Str(d.Source)
            .Str(d.Table)
            .Str(d.Geometry)
            .Int(d.Srid)
            .Int(d.Key.Length);
        foreach (var key in d.Key)
        {
            c.Str(key);
        }

        c.Str(d.Filter is null ? null : Filter(d.Filter));
        c.Raw(d.Extent is { } e ? $"x{NumText(e.MinX)}{NumText(e.MinY)}{NumText(e.MaxX)}{NumText(e.MaxY)}" : "x~;");
        c.Int((long)d.Services);
        c.Int(d.Properties?.Length ?? -1L);
        foreach (var property in d.Properties ?? [])
        {
            c.Str(property);
        }

        c.Int(d.Refresh?.Ticks).Int((long)d.Overview).Int(d.FinestLevel);

        // A mapping again: the order of its entries means nothing.
        c.Int(d.Access.Count);
        foreach (var (client, rights) in d.Access.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            c.Str(client).Int((long)rights);
        }

        // Styles are a mapping: their order means nothing, except that without one called "default" the first is used.
        c.Str(styles.Any(s => s.Name == "default") || styles.IsEmpty ? null : styles[0].Name);
        foreach (var style in styles.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            c.Raw(Style(style));
        }

        return c.ToString();
    }

    private static string NumText(double value) => new Canonical().Real(value).ToString();

    public static string Document(DocumentModel model)
    {
        var c = new Canonical().Tag("mapvolt").Int(Binder.FormatVersion);
        var s = model.Server;
        c.Tag("server").Str(s.Title).Str(s.PublicUrl?.OriginalString).Str(s.FeatureNamespace);
        c.Raw(List(s.TrustedProxies.Select(n => $"{n.BaseAddress}/{n.PrefixLength}")));
        c.Raw(List(s.Cors)).Raw(List(s.Crs));
        var l = s.Limits;
        c.Tag("limits")
            .Int(l.Deadline.Ticks)
            .Int(l.LiveRows)
            .Int(l.WaitingBytes)
            .Int(l.PageFeatures)
            .Int(l.PictureSide);
        // Only when there are clients, so that the text and the digest of a document without them stay as they were.
        if (!model.Clients.IsEmpty)
        {
            c.Tag("clients").Int(model.Clients.Length);
            foreach (var client in model.Clients.Order(StringComparer.Ordinal))
            {
                c.Str(client);
            }
        }

        foreach (var source in model.Sources.OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            c.Raw(Source(source));
        }

        // The order of the layers is the order in Capabilities: part of the digest (specification 1.2).
        foreach (var layer in model.Layers)
        {
            c.Raw(Layer(layer.Definition, layer.Styles));
        }

        return c.ToString();
    }

    private static string List(IEnumerable<string> values)
    {
        var c = new Canonical().Tag("list");
        foreach (var value in values)
        {
            c.Str(value);
        }

        return c.ToString();
    }
}
