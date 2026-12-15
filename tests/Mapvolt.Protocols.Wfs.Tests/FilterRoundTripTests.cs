using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.Filters;
using static Mapvolt.Protocols.Wfs.Tests.Samples;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Random trees, written out in the many forms of FES 2.0 and read back. The expected tree comes from a model of the
/// contract in this file, not from the reader.
/// </summary>
public sealed class FilterRoundTripTests
{
    private const string Features = "urn:mapvolt:features";

    private static readonly (string Element, CompareOperator Operator, CompareOperator Turned)[] _operators =
    [
        ("PropertyIsEqualTo", CompareOperator.Equal, CompareOperator.Equal),
        ("PropertyIsNotEqualTo", CompareOperator.NotEqual, CompareOperator.NotEqual),
        ("PropertyIsLessThan", CompareOperator.Less, CompareOperator.Greater),
        ("PropertyIsGreaterThan", CompareOperator.Greater, CompareOperator.Less),
        ("PropertyIsLessThanOrEqualTo", CompareOperator.LessOrEqual, CompareOperator.GreaterOrEqual),
        ("PropertyIsGreaterThanOrEqualTo", CompareOperator.GreaterOrEqual, CompareOperator.LessOrEqual),
    ];

    private static readonly (string Name, Crs Crs, bool NorthFirst)[] _systems =
    [
        ("urn:ogc:def:crs:EPSG::4326", Wgs84, true),
        ("http://www.opengis.net/def/crs/EPSG/0/4326", Wgs84, true),
        ("EPSG:4326", Wgs84, false),
        ("urn:ogc:def:crs:EPSG::3857", Mercator, false),
        ("EPSG:3857", Mercator, false),
        ("urn:ogc:def:crs:OGC:1.3:CRS84", GeometryPages.Crs84, false),
        ("CRS:84", GeometryPages.Crs84, false),
    ];

    private abstract record M;

    private sealed record Group(string Name, List<M> Items) : M;

    private sealed record Negation(M Item) : M;

    private sealed record Comparison(
        int Operator,
        string Column,
        string Literal,
        object Value,
        bool First,
        string? Case
    ) : M;

    private sealed record Null(string Column) : M;

    private sealed record Pattern(string Literal, string Characters, string Sql, string? Case) : M;

    private sealed record Range(string Lower, string Upper, long From, long To) : M;

    private sealed record Envelope(string? SrsName, Crs Crs, bool NorthFirst, double[] Box) : M;

    [Fact]
    public void Random_trees_read_back_as_the_model_says()
    {
        var random = new Random(20261215);
        for (var round = 0; round < 4_000; round++)
        {
            var model = Generate(random, random.Next(1, 6));
            for (var i = random.Next(4) == 0 ? random.Next(20, 36) : 0; i > 0; i--)
            {
                model = new Negation(model);
            }
            var xml = Document(model, random);
            var (expected, height) = Expect(model);

            if (height <= 32)
            {
                Assert.True(Text(expected) == Tree(xml), $"Expected {Text(expected)} for: {xml}");
            }
            else
            {
                Assert.Equal(Invalid, Refused(xml).Code);
            }
        }
    }

    private static M Generate(Random random, int levels)
    {
        if (levels == 0 || random.Next(3) == 0)
        {
            return Leaf(random);
        }
        return random.Next(5) switch
        {
            0 => new Negation(Generate(random, levels - 1)),
            var n => new Group(
                n % 2 == 0 ? "And" : "Or",
                [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ => Generate(random, levels - 1))]
            ),
        };
    }

    private static M Leaf(Random random)
    {
        switch (random.Next(8))
        {
            case 0:
                return new Null(Pick(random, "kind", "floors", "geom", "ad", "built", "İlçe Sınırı"));
            case 1:
                return LikeOf(random);
            case 2:
                var (from, to) = (random.Next(-50, 50), random.Next(-50, 50));
                return new Range(" " + Invariant(from), Invariant(to) + "\n", from, to);
            case 3:
                var system = random.Next(_systems.Length + 1);
                double[] box = [random.Next(-90, 0), random.Next(-80, 0), random.Next(0, 90), random.Next(0, 80)];
                return system == _systems.Length
                    ? new Envelope(null, Mercator, false, box)
                    : new Envelope(_systems[system].Name, _systems[system].Crs, _systems[system].NorthFirst, box);
        }
        var op = random.Next(_operators.Length);
        var first = random.Next(2) == 0;
        switch (random.Next(4))
        {
            case 0:
                var n = random.Next(3) == 0 ? random.NextInt64() - long.MaxValue / 2 : random.Next(-5, 5);
                return new Comparison(op, "floors", Pad(random) + Invariant(n) + Pad(random), n, first, Case(random));
            case 1:
                var number = Pick(random, "2.5", "-3", "1e3", "0.000001", "12345678901234567890.5");
                return new Comparison(op, "area", $"{Pad(random)}{number}", number, first, null);
            case 2:
                var day = $"2020-01-0{random.Next(1, 10)}";
                return new Comparison(op, "built", $"{day}{Pad(random)}", day, first, Case(random));
            default:
                var text = string.Concat(
                    Enumerable
                        .Range(0, random.Next(5))
                        .Select(_ =>
                            Pick(random, "a", "İ", "ı", "ç", " ", "%", "_", "\\", "&", "<", ">", "\"", "'", "\t")
                        )
                );
                var textCase = Case(random);
                op = IsFalse(textCase) ? op % 2 : op;
                return new Comparison(op, Pick(random, "kind", "ad", "İlçe Sınırı"), text, text, first, textCase);
        }
    }

    private static Pattern LikeOf(Random random)
    {
        var characters = string.Concat("*.!%_\\#?~".OrderBy(_ => random.Next()).Take(3));
        var (literal, sql) = (new StringBuilder(), new StringBuilder());
        for (var i = random.Next(6); i > 0; i--)
        {
            var c = Pick(random, "*", ".", "!", "%", "_", "\\", "#", "?", "~", "a", "İ")[0];
            var at = characters.IndexOf(c, StringComparison.Ordinal);
            if (at < 0 || (at == 2 || random.Next(3) == 0))
            {
                literal.Append(at < 0 ? "" : characters[2..]).Append(c);
                sql.Append(c is '%' or '_' or '\\' ? "\\" : "").Append(c);
            }
            else
            {
                literal.Append(c);
                sql.Append(at == 0 ? '%' : '_');
            }
        }
        return new Pattern(literal.ToString(), characters, sql.ToString(), Case(random));
    }

    private static (RowFilter Tree, int Height) Expect(M model)
    {
        switch (model)
        {
            case Group group:
                var items = Flat(group).Select(Expect).ToList();
                var height = items.Max(item => item.Height) + 1;
                var trees = items.Select(item => item.Tree).ToList();
                return group.Name == "And" ? (new AllOf([.. trees]), height) : (new Or(Lists(trees)), height);
            case Negation negation:
                var (inner, below) = Expect(negation.Item);
                return (new Not(inner), below + 1);
            case Comparison c:
                var (element, op, turned) = _operators[c.Operator];
                var text = c.Column is "kind" or "ad" or "İlçe Sınırı";
                if (text && IsFalse(c.Case))
                {
                    var like = new Like(c.Column, Data(c.Literal), false);
                    return op == CompareOperator.Equal ? (like, 0) : (new Not(like), 1);
                }
                return (new Compare(c.Column, c.First ? turned : op, c.Value), 0);
            case Null isNull:
                return (new IsNull(isNull.Column), 0);
            case Pattern pattern:
                return (new Like("ad", pattern.Sql, !IsFalse(pattern.Case)), 0);
            case Range range:
                return (
                    new AllOf([
                        new Compare("floors", CompareOperator.GreaterOrEqual, (long)range.From),
                        new Compare("floors", CompareOperator.LessOrEqual, (long)range.To),
                    ]),
                    1
                );
            default:
                var box = (Envelope)model;
                return (new PlacedBox(box.Crs, new Box(box.Box[0], box.Box[1], box.Box[2], box.Box[3])), 0);
        }
    }

    private static IEnumerable<M> Flat(Group group) =>
        group.Items.SelectMany(item => item is Group inner && inner.Name == group.Name ? Flat(inner) : [item]);

    /// <summary>Equal tests of one column in an Or: one list at the place of the first, if there are two or more.</summary>
    private static ImmutableArray<RowFilter> Lists(List<RowFilter> items)
    {
        var equal = items.OfType<Compare>().Where(c => c.Operator == CompareOperator.Equal).ToList();
        var result = new List<RowFilter>();
        foreach (var item in items)
        {
            if (item is not Compare { Operator: CompareOperator.Equal } c)
            {
                result.Add(item);
                continue;
            }
            var same = equal.Where(e => e.Column == c.Column).ToList();
            if (ReferenceEquals(same[0], c))
            {
                result.Add(same.Count == 1 ? c : new AnyOf(c.Column, [.. same.Select(e => e.Value)]));
            }
        }
        return [.. result];
    }

    private static string Data(string text) =>
        string.Concat(text.Select(c => c is '%' or '_' or '\\' ? $"\\{c}" : $"{c}"));

    private static string Document(M model, Random random)
    {
        var prefix = Pick(random, "fes:", "", "p7:");
        var space = prefix.Length == 0 ? "xmlns" : $"xmlns:{prefix.TrimEnd(':')}";
        var xml = new StringBuilder(
            $"<{prefix}Filter {space}=\"{Fes}\" xmlns:gml=\"{Gml}\" xmlns:mapvolt=\"{Features}\" xmlns:m=\"{Features}\">"
        );
        Write(xml, model, prefix, random);
        return xml.Append(Gap(random)).Append($"</{prefix}Filter>").ToString();
    }

    private static void Write(StringBuilder x, M model, string f, Random random)
    {
        x.Append(Gap(random));
        switch (model)
        {
            case Group group:
                x.Append($"<{f}{group.Name}>");
                group.Items.ForEach(item => Write(x, item, f, random));
                x.Append(Gap(random)).Append($"</{f}{group.Name}>");
                break;
            case Negation negation:
                x.Append($"<{f}Not>");
                Write(x, negation.Item, f, random);
                x.Append(Gap(random)).Append($"</{f}Not>");
                break;
            case Comparison c:
                var element = _operators[c.Operator].Element;
                var (name, literal) = (Reference(f, c.Column, random), Literal(f, c.Literal, random));
                x.Append($"<{f}{element}{Attribute("matchCase", c.Case)}>")
                    .Append(c.First ? literal + Gap(random) + name : name + Gap(random) + literal)
                    .Append($"</{f}{element}>");
                break;
            case Null isNull:
                x.Append($"<{f}PropertyIsNull>{Reference(f, isNull.Column, random)}</{f}PropertyIsNull>");
                break;
            case Pattern p:
                var characters =
                    Attribute("wildCard", p.Characters[..1])
                    + Attribute("singleChar", p.Characters[1..2])
                    + Attribute("escapeChar", p.Characters[2..])
                    + Attribute("matchCase", p.Case);
                x.Append($"<{f}PropertyIsLike{characters}>{Reference(f, "ad", random)}")
                    .Append($"{Literal(f, p.Literal, random)}</{f}PropertyIsLike>");
                break;
            case Range r:
                x.Append($"<{f}PropertyIsBetween>{Reference(f, "floors", random)}")
                    .Append($"<{f}LowerBoundary>{Literal(f, r.Lower, random)}</{f}LowerBoundary>{Gap(random)}")
                    .Append(
                        $"<{f}UpperBoundary>{Literal(f, r.Upper, random)}</{f}UpperBoundary></{f}PropertyIsBetween>"
                    );
                break;
            case Envelope e:
                var (lower, upper) = e.NorthFirst
                    ? ((e.Box[1], e.Box[0]), (e.Box[3], e.Box[2]))
                    : ((e.Box[0], e.Box[1]), (e.Box[2], e.Box[3]));
                x.Append($"<{f}BBOX>{(random.Next(3) == 0 ? "" : Reference(f, "geom", random))}")
                    .Append($"<gml:Envelope{Attribute("srsName", e.SrsName)}>")
                    .Append($"<gml:lowerCorner>{Invariant(lower.Item1)} {Invariant(lower.Item2)}</gml:lowerCorner>")
                    .Append(
                        $"<gml:upperCorner>{Invariant(upper.Item1)}\n{Invariant(upper.Item2)}</gml:upperCorner></gml:Envelope></{f}BBOX>"
                    );
                break;
        }
    }

    private static string Reference(string f, string column, Random random)
    {
        var name = random.Next(3) switch
        {
            0 => column,
            1 => $"mapvolt:{column}",
            _ => $"m:{column}",
        };
        return $"<{f}ValueReference>{name.Replace(" ", "_x0020_", StringComparison.Ordinal)}</{f}ValueReference>";
    }

    /// <summary>The same text as entities, as character references, or in CDATA.</summary>
    private static string Literal(string f, string text, Random random)
    {
        var written = random.Next(3) switch
        {
            0 when !text.Contains("]]>", StringComparison.Ordinal) => $"<![CDATA[{text}]]>",
            1 => string.Concat(text.Select(c => c is ' ' or '\t' or '\n' ? $"{c}" : $"&#{(int)c};")),
            _ => Escape(text),
        };
        return $"<{f}Literal>{written}</{f}Literal>";
    }

    private static string Attribute(string name, string? value) => value is null ? "" : $" {name}=\"{Escape(value)}\"";

    private static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private static string Gap(Random random) => Pick(random, "", "", " ", "\n ", "<!-- c -->", "<?pi x?>");

    private static string Pad(Random random) => Pick(random, "", "", " ", "\t");

    /// <summary>matchCase as written: missing, or one of the four forms of xs:boolean.</summary>
    private static string? Case(Random random) => Pick(random, null, null, "true", "false", "1", "0");

    private static bool IsFalse(string? matchCase) => matchCase is "false" or "0";

    private static string Invariant(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);

    private static T Pick<T>(Random random, params T[] all) => all[random.Next(all.Length)];
}
