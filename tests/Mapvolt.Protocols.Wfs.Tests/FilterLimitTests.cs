using System.Runtime.ExceptionServices;
using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 15: 1 MB of text, 1,000 terms and 32 levels, counted in the tree that comes out.</summary>
public sealed class FilterLimitTests
{
    private const int Megabyte = 1 << 20;
    private const string Null =
        "<fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull>";
    private const string Between =
        "<fes:PropertyIsBetween><fes:ValueReference>floors</fes:ValueReference><fes:LowerBoundary><fes:Literal>2</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>5</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>";
    private const string Box =
        "<fes:BBOX><gml:Envelope srsName=\"EPSG:3857\"><gml:lowerCorner>1 2</gml:lowerCorner><gml:upperCorner>3 4</gml:upperCorner></gml:Envelope></fes:BBOX>";

    [Fact]
    public void A_filter_of_1_MB_is_read_and_one_character_more_is_refused()
    {
        var plain = Wrap(Null);
        var full = plain.Replace("</fes:Filter>", new string(' ', Megabyte - plain.Length) + "</fes:Filter>");

        Assert.Equal("IsNull(kind)", Tree(full));
        AssertLimit(["1 MB", "1,048,576", "1048576"], ["1,048,577", "1048577"], Refused(full + " "));
        AssertLimit(["1 MB", "1,048,576", "1048576"], ["2,097,152", "2097152"], Refused(full + full));
    }

    /// <summary>A term is a comparison, Like, Between, Null or BBOX, counted as sent: also when an Or becomes one list.</summary>
    [Theory]
    [InlineData(1_000)]
    [InlineData(1_001)]
    public void At_most_1000_terms(int count)
    {
        string[] terms =
        [
            Compare("PropertyIsGreaterThan", "floors", "1"),
            Compare("PropertyIsLike", "ad", "a*", attributes: " wildCard=\"*\" singleChar=\".\" escapeChar=\"!\""),
            Null,
            Between,
            Box,
        ];
        string[] all =
        [
            Wrap(
                $"<fes:And>{string.Concat(Enumerable.Range(0, count).Select(i => terms[i % terms.Length]))}</fes:And>"
            ),
            Wrap(
                $"<fes:Or>{string.Concat(Enumerable.Range(0, count).Select(i => Compare("PropertyIsEqualTo", "kind", $"k{i}")))}</fes:Or>"
            ),
        ];
        foreach (var xml in all)
        {
            if (count <= 1_000)
            {
                Read(xml);
            }
            else
            {
                AssertLimit(["1,000", "1000"], ["1,001", "1001"], Refused(xml));
            }
        }
    }

    [Fact]
    public void A_style_of_QGIS_with_999_categories_and_a_box_has_exactly_1000_terms()
    {
        var xml = RecordedFilterTests.Recorded("qgis-replay-cat-1000-one-off");
        var values = Enumerable.Range(0, 1_000).Where(i => i != 7).Select(i => $"'mah{i:D4}'");

        Assert.Equal(
            $"AllOf(PlacedBox(EPSG:3857, 3223820 5011900 3224540 5012300), AnyOf(kind, [{string.Join(", ", values)}]))",
            Tree(xml)
        );
        var more = Compare("PropertyIsEqualTo", "mapvolt:kind", "mah0007");
        AssertLimit(["1,000", "1000"], ["1,001", "1001"], Refused(xml.Replace("</fes:Or>", more + "</fes:Or>")));
    }

    /// <summary>The top of the tree is level 0, as FilterSql counts it. Between becomes AllOf, so it adds a level.</summary>
    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    public void At_most_32_levels_below_the_top(int levels)
    {
        var nots = Nest(levels, _ => "Not", Null);
        var mixed = Nest(levels, i => i % 2 == 0 ? "And" : "Or", Null);
        var between = Nest(levels - 1, _ => "Not", Between);
        foreach (var predicate in new[] { nots, mixed, between })
        {
            if (levels <= 32)
            {
                Of(predicate);
            }
            else
            {
                AssertLimit(["32"], ["33"], RefusedOf(predicate));
            }
        }
    }

    [Fact]
    public void And_in_And_and_Or_in_Or_add_no_level()
    {
        Assert.Equal(
            $"AllOf({string.Join(", ", Enumerable.Repeat("IsNull(kind)", 501))})",
            Of(Nest(500, _ => "And", Null))
        );
        Assert.Equal("Or(IsNull(kind), IsNull(kind), IsNull(kind))", Of(Nest(2, _ => "Or", Null)));
    }

    /// <summary>
    /// On a stack of 256 KB a reader that calls itself for each level overflows, and the whole run stops: that is the
    /// failure.
    /// </summary>
    [Fact]
    public void Ten_thousand_levels_need_no_deep_stack()
    {
        var ors = string.Concat(Enumerable.Repeat("<fes:Or>", 10_000));
        var or = $"{ors}{Compare("PropertyIsEqualTo", "kind", "a")}{ors.Replace("<", "</")}";
        Assert.Equal("Equal(kind, 'a')", OnSmallStack(() => Of(or)));

        var nots = string.Concat(Enumerable.Repeat("<fes:Not>", 10_000));
        OnSmallStack(() => RefusedOf($"{nots}{Null}{nots.Replace("<", "</")}"));
        OnSmallStack(() => RefusedOf(Nest(3_000, i => i % 2 == 0 ? "And" : "Or", Null)));
    }

    /// <summary>Containers inside each other, each with one test beside the next; the innermost holds two.</summary>
    private static string Nest(int levels, Func<int, string> name, string test)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < levels; i++)
        {
            text.Append($"<fes:{name(i)}>").Append(name(i) == "Not" ? "" : test);
        }
        text.Append(test);
        for (var i = levels - 1; i >= 0; i--)
        {
            text.Append($"</fes:{name(i)}>");
        }
        return text.ToString();
    }

    private static void AssertLimit(string[] limit, string[] found, WfsException error)
    {
        Assert.Equal(Invalid, error.Code);
        Assert.True(limit.Any(error.Message.Contains), $"No limit in: {error.Message}");
        Assert.True(found.Any(error.Message.Contains), $"Not what was found in: {error.Message}");
    }

    private static T OnSmallStack<T>(Func<T> work)
    {
        var (result, failure) = (default(T), default(ExceptionDispatchInfo));
        var thread = new Thread(
            () =>
            {
                try
                {
                    result = work();
                }
                catch (Exception e)
                {
                    failure = ExceptionDispatchInfo.Capture(e);
                }
            },
            256 * 1024
        );
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result!;
    }
}
