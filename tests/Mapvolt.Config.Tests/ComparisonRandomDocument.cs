using System.Globalization;
using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>
/// A value as the document may write it. All spellings mean the same; the first one names the meaning, so two values
/// are equal exactly when their first spellings are. The first one is also how the comparison shows it: the largest unit
/// that divides a duration or a size, small letters in a colour.
/// </summary>
internal sealed record Literal(params string[] Spellings)
{
    public string Meaning => Spellings[0];

    /// <summary>For a condition: the meaning of each column, by its name.</summary>
    public IReadOnlyDictionary<string, string>? Columns { get; init; }
}

/// <summary>A key that holds one value.</summary>
/// <param name="Default">What the document fills in when the key is missing. Null: then nothing is set.</param>
internal sealed record Key(
    string Name,
    Func<Random, RandomDocument, Literal> Make,
    Literal? Default = null,
    bool Required = false
);

/// <summary>A mapping with fixed keys: values, and other mappings that may be missing.</summary>
internal sealed record Shape(string Pattern, Key[] Keys, (string Name, Shape Shape)[] Blocks);

/// <summary>A mapping of a random document.</summary>
internal sealed class Part(Shape shape)
{
    public Shape Shape { get; } = shape;
    public Dictionary<string, Literal> Values { get; } = [];
    public Dictionary<string, Part> Blocks { get; } = [];

    public Part Copy()
    {
        var copy = new Part(Shape);
        foreach (var (key, value) in Values)
        {
            copy.Values.Add(key, value);
        }

        foreach (var (key, value) in Blocks)
        {
            copy.Blocks.Add(key, value.Copy());
        }

        return copy;
    }
}

internal sealed record RandomStyle(string Name, Part Head, List<Part> Rules)
{
    public RandomStyle Copy() => new(Name, Head.Copy(), [.. Rules.Select(r => r.Copy())]);
}

internal sealed record RandomLayer(string Name, Part Head, List<RandomStyle> Styles)
{
    public RandomLayer Copy() => new(Name, Head.Copy(), [.. Styles.Select(s => s.Copy())]);

    /// <summary>The style for requests without one, when no style is called "default": the first. Otherwise null.</summary>
    public string? FirstStyleCounts =>
        Styles.Count == 0 || Styles.Any(s => s.Name == "default") ? null : Styles[0].Name;

    /// <summary>The style that answers an empty STYLES=. The server makes one called "default" if there is none.</summary>
    public string StyleByDefault => FirstStyleCounts ?? "default";
}

/// <summary>
/// A valid document with random content, for the property test of the comparison. It knows what each value means, so a
/// test can say which keys differ without asking the code under test. The keys come from sections 1.2 and 2.1 of the
/// specification.
/// </summary>
internal sealed class RandomDocument
{
    public const string Mark = "COMMENTMARK";

    private static readonly string[] Words = ["Yollar", "Parcels", "İçme suyu", "Ağaçlar", "a -> b", "(old)", "x: y"];
    private static readonly string[] Columns = ["status", "class", "lanes", "Bina Adı", "geom"];

    /// <summary>Texts that read like something else: a comparison, a key that is not set, the arrow of a change.</summary>
    private static readonly string[] Traps = ["gt N", "lt N", "gte N", "ne N", "(not set)", "~", " N", "N ", "a -> N"];

    public Part Server { get; private init; } = new(ServerShape);
    public Part Wfs { get; private init; } = new(WfsShape);
    public Part Limits { get; private init; } = new(LimitsShape);
    public List<(string Name, Part Head)> Sources { get; private init; } = [];
    public List<RandomLayer> Layers { get; private init; } = [];

    public RandomDocument Copy() =>
        new()
        {
            Server = Server.Copy(),
            Wfs = Wfs.Copy(),
            Limits = Limits.Copy(),
            Sources = [.. Sources.Select(s => (s.Name, s.Head.Copy()))],
            Layers = [.. Layers.Select(l => l.Copy())],
        };

    // ---- the keys ----

    private static Literal L(params string[] spellings) => new(spellings);

    private static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static Literal Number(int hundredths) =>
        hundredths % 100 == 0
            ? L(N(hundredths / 100), N(hundredths / 100) + ".0")
            : L(N(hundredths / 100.0), N(hundredths / 100.0) + "0");

    private static Literal Text(string text) => L($"\"{text}\"", $"'{text}'");

    private static Literal Colour(Random random, RandomDocument _)
    {
        var colour = $"#{random.Next(1 << 24):x6}";
        return random.Next(4) == 0
            ? L($"\"{colour}{random.Next(255):x2}\"")
            : L($"\"{colour}\"", $"\"{colour.ToUpperInvariant()}\"", $"'{colour}ff'");
    }

    private static Literal List(Random random, string[] from, int min, bool single = false)
    {
        var items = from.ToArray();
        random.Shuffle(items);
        items = items[..random.Next(min, items.Length + 1)];
        var text = "[" + string.Join(", ", items) + "]";
        return single && items.Length == 1 ? L(text, items[0]) : L(text, text.Replace(", ", " ,  "));
    }

    private static Literal Duration(Random random, RandomDocument _) =>
        random.Next(3) switch
        {
            0 => Whole(random.Next(2, 11), "m", 60, "s"),
            1 => Whole(random.Next(61, 119), "s", 1000, "ms"),
            _ => L($"{random.Next(60_001, 60_999)}ms"),
        };

    private static Literal Whole(int amount, string unit, int times, string smaller) =>
        L($"{amount}{unit}", $"{amount * times}{smaller}");

    private static Literal Size(Random random, RandomDocument _)
    {
        var amount = random.Next(1, 1000);
        return random.Next(2) == 0
            ? L($"{amount}MB", $"{amount * 1024}KB", $"{(long)amount << 20}")
            : L($"{((long)amount << 20) + 1}", $"{((long)amount << 20) + 1}B");
    }

    private static Literal Scalar(Random random) =>
        random.Next(7) switch
        {
            0 => L(random.Next(100_000).ToString(CultureInfo.InvariantCulture)),
            1 => L($"\"{random.Next(100_000)}\""),
            2 => L($"{random.Next(100_000)}.5"),
            3 => L(random.Next(2) == 0 ? "true" : "false"),
            4 => Text(Traps[random.Next(Traps.Length)].Replace("N", $"{random.Next(100)}", StringComparison.Ordinal)),
            _ => L($"\"Değer {random.Next(100_000)}\"", $"'Değer {random.Next(100_000)}'"),
        };

    private static Literal Condition(Random random)
    {
        string Value() => Scalar(random).Meaning;
        string Ordered() => random.Next(100_000).ToString(CultureInfo.InvariantCulture);
        switch (random.Next(8))
        {
            case 0:
                return L("null", "~");
            case 1: // the order of a list of values means nothing
                string[] values = [Value(), Value(), Ordered()];
                return L($"[{string.Join(", ", values)}]", $"[{string.Join(", ", values.Reverse())}]");
            case 2:
                var (above, below) = (Ordered(), Ordered());
                return L($"{{ gt: {above}, lt: {below} }}", $"{{ lt: {below}, gt: {above} }}");
            case 3:
                return L($"{{ gte: {Ordered()}, lte: {Ordered()} }}");
            case 4:
                return L($"{{ ne: {Value()} }}");
            case 5:
                var equal = $"\"eq{Ordered()}\"";
                return L($"{{ eq: {equal} }}", equal);
            default:
                return L(Value());
        }
    }

    private static Literal Filter(Random random, RandomDocument _)
    {
        var columns = Columns.ToArray();
        random.Shuffle(columns);
        var parts = columns
            .Take(random.Next(1, 4))
            .Order(StringComparer.Ordinal)
            .Select(c => (Column: c, Condition: Condition(random)))
            .ToArray();
        var first = parts.Select(p => $"\"{p.Column}\": {p.Condition.Meaning}");
        var other = parts.Reverse().Select(p => $"\"{p.Column}\": {p.Condition.Spellings[^1]}");
        return L($"{{ {string.Join(", ", first)} }}", $"{{ {string.Join(", ", other)} }}") with
        {
            Columns = parts.ToDictionary(p => p.Column, p => p.Condition.Meaning),
        };
    }

    private static Literal Extent(Random random, RandomDocument _)
    {
        double[] box =
        [
            -random.Next(1, 100_000) / 8.0,
            -random.Next(1, 100_000),
            random.Next(1, 1_000_000_000),
            random.Next(1, 100_000) / 4.0,
        ];
        return L("[" + string.Join(", ", box.Select(N)) + "]");
    }

    private static Literal Dash(Random random, RandomDocument _) =>
        L(
            "["
                + string.Join(
                    ", ",
                    Enumerable.Range(0, 2 * random.Next(1, 4)).Select(_ => N(random.Next(1, 99) / 10.0))
                )
                + "]"
        );

    private static Literal Width(Random random, RandomDocument _) => Number(random.Next(1, 40) * 10);

    private static Key[] StrokeKeys(params Key[] more) =>
        [new("color", Colour, Required: true), new("width", Width, L("1", "1.0")), .. more];

    private static readonly Shape ServerShape = new(
        "server",
        [
            new("title", (r, _) => Text($"{Words[r.Next(Words.Length)]} {r.Next(1000)}"), L("\"Mapvolt\"", "Mapvolt")),
            new("public_url", (r, _) =>
                Text($"https://m{r.Next(9)}.example.org{new[] { "", "/", "/gis" }[r.Next(3)]}")
            ),
            new("trusted_proxies", (r, _) => List(r, ["10.0.0.0/8", "192.168.1.7/32", "fd00::/8"], 1), L("[]")),
            new("cors", (r, _) => List(r, ["\"https://a.org\"", "\"https://b.org\"", "\"http://c:81\""], 1), L("[]")),
            new("crs", (r, _) => List(r, ["\"EPSG:5254\"", "\"EPSG:2320\"", "\"EPSG:3857\""], 1), L("[]")),
        ],
        []
    );

    private static readonly Shape WfsShape = new(
        "wfs",
        [new("namespace", (r, _) => Text($"urn:example:{r.Next(1000)}"))],
        []
    );

    private static readonly Shape LimitsShape = new(
        "limits",
        [
            new("deadline", Duration, L("10s", "10000ms")),
            new("live_rows", (r, _) => L($"{r.Next(1, 100_000_000)}"), L("2000000")),
            new("waiting_bytes", Size, L("128MB", "131072KB", "134217728")),
            new("page_features", (r, _) => L($"{r.Next(1, 1_000_000)}"), L("10000", "+10000")),
            new("picture_side", (r, _) => L($"{r.Next(16, 4097)}")),
        ],
        []
    );

    private static readonly Shape SourceShape = new(
        "sources.*",
        [
            new(
                "connection",
                (r, _) => r.Next(3) == 0 ? L($"\"file:/run/db{r.Next(1000)}\"") : L($"\"env:DB_{r.Next(1000)}\""),
                Required: true
            ),
            new("transfer", (r, _) => L(r.Next(2) == 0 ? "wkb" : "twkb"), L("twkb")),
            new("random_page_cost", (r, _) => Number(r.Next(1, 1000)), L("1.1", "1.10")),
        ],
        []
    );

    private static readonly Shape LayerShape = new(
        "layers.*",
        [
            new("title", (r, _) => Text($"{Words[r.Next(Words.Length)]} {r.Next(1000)}")), // the default is the name
            new("abstract", (r, _) => Text($"About {Words[r.Next(Words.Length)]} {r.Next(1000)}")),
            new("source", (r, d) => L(d.Sources[r.Next(d.Sources.Count)].Name), Required: true),
            new("table", (r, _) => Text($"s{r.Next(3)}.Tablo ş{r.Next(1000)}"), Required: true),
            new("geometry", (r, _) => L($"geom{r.Next(9)}")),
            new("srid", (r, _) => L($"{r.Next(1, 999_999)}")),
            new("key", (r, _) => List(r, ["id", "\"Sıra No\"", "code"], 1, single: true)),
            new("filter", Filter),
            new("extent", Extent),
            new(
                "services",
                (r, _) => new[] { L("[wms]"), L("[wfs]"), L("[wms, wfs]", "[wfs, wms]") }[r.Next(3)],
                L("[wms, wfs]", "[wfs, wms]")
            ),
            new("properties", (r, _) => List(r, ["name", "\"Adı\"", "height", "opened_at"], 0)),
            new("refresh", (r, d) =>
                r.Next(4) switch
                {
                    0 => Whole(r.Next(1, 24), "h", 60, "m"),
                    1 => Whole(r.Next(1, 9), "d", 24, "h"),
                    _ => Duration(r, d),
                }
            ),
            new(
                "overview",
                (r, _) =>
                    r.Next(3) == 0 ? L("auto")
                    : r.Next(3) == 0 ? L("off")
                    : L($"{{ finest: {r.Next(25)} }}"),
                L("auto")
            ),
        ],
        []
    );

    private static readonly Shape StyleShape = new(
        "layers.*.styles.*",
        [new("opacity", (r, _) => Number(r.Next(0, 101)), L("1", "1.0"))],
        []
    );

    private const string Rule = "layers.*.styles.*.rules[*]";

    private static readonly Shape CasingShape = new(Rule + ".stroke.casing", StrokeKeys(), []);

    private static readonly Shape RuleShape = new(
        Rule,
        [new("when", Filter), new("fill", Colour)],
        [
            (
                "scale",
                new Shape(
                    Rule + ".scale",
                    [
                        new("from", (r, _) => L($"{r.Next(1, 5000)}"), L("0", "0.0")),
                        new("to", (r, _) => L($"{r.Next(5001, 1_000_000)}")),
                    ],
                    []
                )
            ),
            ("stroke", new Shape(Rule + ".stroke", StrokeKeys(new Key("dash", Dash)), [("casing", CasingShape)])),
            (
                "symbol",
                new Shape(
                    Rule + ".symbol",
                    [
                        new(
                            "shape",
                            (r, _) => L(new[] { "circle", "square", "triangle", "diamond", "cross" }[r.Next(5)]),
                            Required: true
                        ),
                        new("size", Width, L("6", "6.0")),
                        new("fill", Colour),
                    ],
                    [("stroke", new Shape(Rule + ".symbol.stroke", StrokeKeys(), []))]
                )
            ),
        ]
    );

    // ---- making a document ----

    public static RandomDocument Create(Random random)
    {
        var document = new RandomDocument();
        foreach (var name in new[] { "city", "Lake-2", "_old", "source" }.Take(random.Next(1, 5)))
        {
            document.Sources.Add((name, document.Fill(random, SourceShape)));
        }

        foreach (var part in new[] { document.Server, document.Wfs, document.Limits })
        {
            document.FillInto(random, part, 0.3);
        }

        string[] names = ["roads", "parcels", "server", "lakes", "stops", "source", "Bina_2", "a-b"];
        random.Shuffle(names);
        foreach (var name in names.Take(random.Next(0, 6)))
        {
            document.Layers.Add(document.CreateLayer(random, name));
        }

        return document;
    }

    public Part CreateSource(Random random) => Fill(random, SourceShape);

    public RandomLayer CreateLayer(Random random, string name)
    {
        var layer = new RandomLayer(name, Fill(random, LayerShape), []);
        string[] styles = ["default", "night", "outline", "rules"];
        random.Shuffle(styles);
        foreach (var style in styles.Take(random.Next(0, 4)))
        {
            layer.Styles.Add(CreateStyle(random, style));
        }

        return layer;
    }

    public RandomStyle CreateStyle(Random random, string name) =>
        new(
            name,
            Fill(random, StyleShape),
            [.. Enumerable.Range(0, random.Next(1, 6)).Select(_ => CreateRule(random))]
        );

    /// <summary>A rule with a fill of a random colour, so that two rules of a document are not equal by chance.</summary>
    public Part CreateRule(Random random)
    {
        var rule = Fill(random, RuleShape);
        rule.Values["fill"] = Colour(random, this);
        return rule;
    }

    /// <summary>A mapping with its required keys, some of the others, and at least one if it must not be empty.</summary>
    public Part Fill(Random random, Shape shape)
    {
        var part = new Part(shape);
        FillInto(random, part, 0.35);
        return part;
    }

    private void FillInto(Random random, Part part, double share)
    {
        foreach (var key in part.Shape.Keys)
        {
            if (key.Required || random.NextDouble() < share)
            {
                part.Values[key.Name] = key.Make(random, this);
            }
        }

        foreach (var (name, shape) in part.Shape.Blocks)
        {
            if (random.NextDouble() < share)
            {
                part.Blocks[name] = Fill(random, shape);
            }
        }

        if (part.Shape.Pattern.EndsWith(".scale", StringComparison.Ordinal) && part.Values.Count == 0)
        {
            part.Values["to"] = part.Shape.Keys[1].Make(random, this);
        }

        if (part.Shape.Pattern.EndsWith(".symbol", StringComparison.Ordinal) && part.Blocks.Count == 0)
        {
            part.Values["fill"] = Colour(random, this); // a symbol without fill and stroke is refused
        }
    }

    // ---- writing it ----

    /// <summary>
    /// The text of the document. What carries no meaning is random: the order of keys, spellings, defaults that are
    /// written out, comments, empty lines, block or flow style.
    /// </summary>
    public string Write(Random random)
    {
        var text = new StringBuilder();
        var sections = new List<Action>
        {
            () => Line(random, text, 0, "version: 1"),
            () => Section(random, text, "server", Server),
            () => Section(random, text, "wfs", Wfs),
            () => Section(random, text, "limits", Limits),
            () =>
            {
                Line(random, text, 0, "sources:");
                var sources = Sources.ToArray();
                random.Shuffle(sources);
                foreach (var (name, head) in sources)
                {
                    Line(random, text, 2, $"{name}:");
                    Entries(random, text, 4, head, ["type: postgis"]);
                }
            },
            () =>
            {
                Line(random, text, 0, "layers:");
                Layers.ForEach(l => WriteLayer(random, text, l));
            },
        };
        var order = sections.ToArray();
        random.Shuffle(order);
        foreach (var write in order)
        {
            write();
        }

        return text.ToString();
    }

    private static void Line(Random random, StringBuilder text, int indent, string content)
    {
        if (random.Next(12) == 0)
        {
            text.Append(random.Next(2) == 0 ? "\n" : $"# {Mark} password={random.Next(1000)}\n");
        }

        text.Append(' ', indent).Append(content).Append(random.Next(12) == 0 ? $"   # {Mark}\n" : "\n");
    }

    private static void Section(Random random, StringBuilder text, string name, Part part)
    {
        Line(random, text, 0, $"{name}:");
        Entries(random, text, 2, part, []);
    }

    private static void WriteLayer(Random random, StringBuilder text, RandomLayer layer)
    {
        Line(random, text, 2, $"{layer.Name}:");
        List<string> more =
            layer.Head.Values.ContainsKey("title") || random.Next(5) > 0 ? [] : [$"title: {layer.Name}"];
        Entries(random, text, 4, layer.Head, more);
        if (layer.Styles.Count == 0)
        {
            return;
        }

        Line(random, text, 4, "styles:");
        var styles = layer.Styles.ToArray();
        if (layer.FirstStyleCounts is null)
        {
            random.Shuffle(styles);
        }

        foreach (var style in styles)
        {
            Line(random, text, 6, $"{style.Name}:");
            Entries(random, text, 8, style.Head, []);
            Line(random, text, 8, "rules:");
            foreach (var rule in style.Rules)
            {
                Line(random, text, 10, "-");
                Entries(random, text, 12, rule, []);
            }
        }
    }

    private static void Entries(Random random, StringBuilder text, int indent, Part part, IEnumerable<string> more)
    {
        var entries = part
            .Values.Select(v =>
                (v.Key, Write: (Action)(() => Line(random, text, indent, $"{v.Key}: {Any(random, v.Value)}")))
            )
            .Concat(more.Select(m => ("", (Action)(() => Line(random, text, indent, m)))))
            .Concat(
                Unwritten(random, part)
                    .Select(d =>
                        ("", (Action)(() => Line(random, text, indent, $"{d.Name}: {Any(random, d.Default!)}")))
                    )
            )
            .Concat(
                part.Blocks.Select(b =>
                    (
                        b.Key,
                        (Action)(
                            () =>
                            {
                                if (random.Next(2) == 0)
                                {
                                    Line(random, text, indent, $"{b.Key}: {Flow(random, b.Value)}");
                                    return;
                                }

                                Line(random, text, indent, $"{b.Key}:");
                                Entries(random, text, indent + 2, b.Value, []);
                            }
                        )
                    )
                )
            )
            .ToArray();
        random.Shuffle(entries);
        foreach (var (_, write) in entries)
        {
            write();
        }
    }

    private static string Flow(Random random, Part part) =>
        "{ "
        + string.Join(
            ", ",
            part.Values.Select(v => $"{v.Key}: {Any(random, v.Value)}")
                .Concat(part.Blocks.Select(b => $"{b.Key}: {Flow(random, b.Value)}"))
        )
        + " }";

    private static string Any(Random random, Literal literal) =>
        literal.Spellings[random.Next(literal.Spellings.Length)];

    private static IEnumerable<Key> Unwritten(Random random, Part part) =>
        part.Shape.Keys.Where(k => k.Default is not null && !part.Values.ContainsKey(k.Name) && random.Next(6) == 0);
}
