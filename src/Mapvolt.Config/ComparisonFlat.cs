using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>One key of a part of the document, with the text of its value. A key that is not set has no entry.</summary>
internal readonly record struct KeyText(int Rank, string Path, string Value);

/// <summary>
/// Every key of a part of the document as a list, in the order of the specification. This is the only place that reads
/// the keys, so it is also the place where a forgotten key shows.
///
/// How a key that somebody adds to the document is noticed:
/// 1. Eight records are taken apart with a deconstruction that names ALL their members: the server, the limits, a
///    source, a layer, a style, a rule, a stroke and a symbol. A member that is added to one of them makes this file
///    fail to build, until the key is written here. A test checks that none of them has a member outside the
///    deconstruction.
/// 2. Other types are read by name, so the compiler says nothing about a new member: the box of an extent, the colour,
///    the conditions (Compare, AnyOf, IsNull, AllOf), LayerModel and DocumentModel. A test lists their members; it fails
///    when one is added, until the comparison shows it and the list is changed.
/// 3. A key that is missed in spite of that is caught at run time: the digest of a layer is compared first, and a layer
///    with another digest whose keys show no difference is reported by <see cref="Changes.Guard"/> as "changed, but
///    this text cannot say how", never left out. The net says nothing when the layer has another line: two different
///    values must never have the same text (<see cref="Show"/>).
/// A rank is the place of a key in the list, so every <c>Put</c> counts, also for a key that is not set.
/// </summary>
internal sealed class Flat
{
    private int _rank;

    public List<KeyText> Keys { get; } = [];

    private void Put(string path, string? value)
    {
        _rank++;
        if (value is not null)
        {
            Keys.Add(new KeyText(_rank, path, value));
        }
    }

    /// <summary>Several keys in one place, sorted by name: the columns of a condition.</summary>
    private void PutAll(IEnumerable<(string Path, string Value)> keys)
    {
        _rank++;
        Keys.AddRange(
            keys.OrderBy(k => k.Path, StringComparer.Ordinal).Select(k => new KeyText(_rank, k.Path, k.Value))
        );
    }

    /// <summary>The keys of two versions side by side, in order. A version that does not have a key gives null.</summary>
    public static IEnumerable<(KeyText? Was, KeyText? Now)> Merge(Flat before, Flat after)
    {
        List<KeyText> x = before.Keys,
            y = after.Keys;
        for (int i = 0, j = 0; i < x.Count || j < y.Count; )
        {
            var order =
                i == x.Count ? 1
                : j == y.Count ? -1
                : x[i].Rank != y[j].Rank ? x[i].Rank - y[j].Rank
                : string.CompareOrdinal(x[i].Path, y[j].Path);
            yield return (order <= 0 ? x[i] : null, order >= 0 ? y[j] : null);
            i += order <= 0 ? 1 : 0;
            j += order >= 0 ? 1 : 0;
        }
    }

    private static string Names(IEnumerable<string> names) => Show.List(names.Select(Show.Word));

    public static Flat Server(ServerSettings server)
    {
        var (title, publicUrl, proxies, cors, crs, featureNamespace, limits) = server;
        var (deadline, liveRows, waitingBytes, pageFeatures, pictureSide) = limits;
        var f = new Flat();
        f.Put("server.title", Show.Quote(title));
        f.Put("server.public_url", publicUrl is null ? null : Show.Word(publicUrl.OriginalString));
        f.Put("server.trusted_proxies", Names(proxies.Select(n => $"{n.BaseAddress}/{n.PrefixLength}")));
        f.Put("server.cors", Names(cors));
        f.Put("server.crs", Names(crs));
        f.Put("wfs.namespace", featureNamespace is null ? null : Show.Word(featureNamespace));
        f.Put("limits.deadline", Show.Duration(deadline));
        f.Put("limits.live_rows", Show.Number(liveRows));
        f.Put("limits.waiting_bytes", Show.Size(waitingBytes));
        f.Put("limits.page_features", Show.Number(pageFeatures));
        f.Put("limits.picture_side", pictureSide is { } side ? Show.Number(side) : null);
        return f;
    }

    public static Flat Source(SourceDefinition source)
    {
        var (_, connection, transfer, randomPageCost) = source; // the name is the identity, not a key
        var f = new Flat();
        f.Put("connection", Show.Word(connection)); // the reference, as written: never what is behind it
        f.Put("transfer", $"{transfer}".ToLowerInvariant());
        f.Put("random_page_cost", Show.Number(randomPageCost));
        return f;
    }

    public static Flat Layer(LayerDefinition layer)
    {
        var (
            name,
            title,
            text,
            source,
            table,
            geometry,
            srid,
            key,
            filter,
            extent,
            services,
            properties,
            refresh,
            overview,
            finest,
            access
        ) = layer;
        var f = new Flat();
        f.Put("title", title == name ? null : Show.Quote(title)); // the reader fills in the name
        f.Put("abstract", text.Length == 0 ? null : Show.Quote(text));
        f.Put("source", Show.Word(source));
        f.Put("table", Show.Word(table));
        f.Put("geometry", geometry is null ? null : Show.Word(geometry));
        f.Put("srid", srid is { } id ? Show.Number(id) : null);
        f.Put("key", key.IsEmpty ? null : Names(key));
        f.PutAll(Conditions("filter", filter));
        f.Put(
            "extent",
            extent is { } b ? Show.List(new[] { b.MinX, b.MinY, b.MaxX, b.MaxY }.Select(v => Show.Number(v))) : null
        );
        var served = Enum.GetValues<LayerServices>().Where(s => s != 0 && services.HasFlag(s));
        f.Put("services", Show.List(served.Select(s => $"{s}".ToLowerInvariant())));
        f.Put("properties", properties is { } list ? Names(list) : null);
        f.Put("refresh", refresh is { } every ? Show.Duration(every) : null);
        f.Put(
            "overview",
            overview == OverviewMode.Fixed ? $"{{ finest: {finest} }}" : $"{overview}".ToLowerInvariant()
        );
        f.PutAll(access.Select(a => ($"access.{Show.Word(a.Key)}", $"{a.Value}".ToLowerInvariant())));
        return f;
    }

    /// <summary>The keys of a style itself. Its name is the identity; its rules are compared one by one.</summary>
    public static Flat Style(StyleModel style)
    {
        var (_, opacity, _) = style;
        var f = new Flat();
        f.Put("opacity", Show.Number(opacity));
        return f;
    }

    public static Flat Rule(RuleModel rule)
    {
        var (when, from, to, fill, line, symbol) = rule;
        var f = new Flat();
        f.PutAll(Conditions("when", when));
        f.Put("scale.from", from == 0 ? null : Show.Number(from));
        f.Put("scale.to", double.IsPositiveInfinity(to) ? null : Show.Number(to));
        f.Put("fill", fill is { } c ? Show.Colour(c) : null);
        f.PutStroke("stroke", line);
        var (shape, size, symbolFill, outline) = symbol ?? new Symbol(default, 0, null, null);
        f.Put("symbol.shape", symbol is null ? null : $"{shape}".ToLowerInvariant());
        f.Put("symbol.size", symbol is null ? null : Show.Number(size));
        f.Put("symbol.fill", symbolFill is { } sc ? Show.Colour(sc) : null);
        f.PutStroke("symbol.stroke", outline);
        return f;
    }

    private void PutStroke(string prefix, Stroke? stroke)
    {
        if (stroke is null)
        {
            _rank += 5; // the same keys as below, none of them set
            return;
        }

        var (color, width, dash, casingColor, casingWidth) = stroke;
        Put($"{prefix}.color", Show.Colour(color));
        Put($"{prefix}.width", Show.Number(width));
        Put($"{prefix}.dash", dash.IsEmpty ? null : Show.List(dash.Select(d => Show.Number(d))));
        Put($"{prefix}.casing.color", casingColor is { } cc ? Show.Colour(cc) : null);
        Put($"{prefix}.casing.width", casingColor is null ? null : Show.Number(casingWidth));
    }

    /// <summary>
    /// One key per column, conditions sorted as the digest sorts them and values of a list too, so two writings with the
    /// same digest give the same text.
    /// </summary>
    private static IEnumerable<(string Path, string Value)> Conditions(string prefix, RowFilter? filter) =>
        filter is null
            ? []
            : Leaves(filter)
                .GroupBy(Column)
                .Select(g =>
                    (
                        $"{prefix}.{Show.Word(g.Key)}",
                        string.Join(", ", g.OrderBy(Canonical.Filter, StringComparer.Ordinal).Select(Condition))
                    )
                );

    private static IEnumerable<RowFilter> Leaves(RowFilter? filter) =>
        filter switch
        {
            null => [],
            AllOf all => all.Items.SelectMany(Leaves),
            _ => [filter],
        };

    private static string Column(RowFilter filter) =>
        filter switch
        {
            Compare c => c.Column,
            AnyOf a => a.Column,
            IsNull n => n.Column,
            _ => throw new ArgumentOutOfRangeException(nameof(filter)),
        };

    private static string Condition(RowFilter filter) =>
        filter switch
        {
            Compare { Operator: CompareOperator.Equal } c => Show.Value(c.Value),
            Compare c => $"{Operator(c.Operator)} {Show.Value(c.Value)}",
            AnyOf a => Show.List(a.Values.Select(Show.Value).Order(StringComparer.Ordinal)),
            _ => "null",
        };

    private static string Operator(CompareOperator op) =>
        op switch
        {
            CompareOperator.NotEqual => "ne",
            CompareOperator.Greater => "gt",
            CompareOperator.GreaterOrEqual => "gte",
            CompareOperator.Less => "lt",
            _ => "lte",
        };
}
