using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Tests 12, 17 and 18: each operator, Like and matchCase, and the lists made from Or.</summary>
public sealed class FilterOperatorTests
{
    private const string Gdal = " wildCard=\"*\" singleChar=\".\" escapeChar=\"!\"";
    private const string Qgis = " wildCard=\"%\" singleChar=\"_\" escapeChar=\"\\\"";

    [Theory]
    [InlineData("PropertyIsEqualTo", "Equal", "Equal")]
    [InlineData("PropertyIsNotEqualTo", "NotEqual", "NotEqual")]
    [InlineData("PropertyIsLessThan", "Less", "Greater")]
    [InlineData("PropertyIsGreaterThan", "Greater", "Less")]
    [InlineData("PropertyIsLessThanOrEqualTo", "LessOrEqual", "GreaterOrEqual")]
    [InlineData("PropertyIsGreaterThanOrEqualTo", "GreaterOrEqual", "LessOrEqual")]
    public void A_comparison_turns_round_with_the_literal_first(string element, string property, string literal)
    {
        Assert.Equal($"{property}(floors, 5)", Of(Compare(element, "floors", "5")));
        Assert.Equal($"{literal}(floors, 5)", Of(Compare(element, "floors", "5", literalFirst: true)));
        Assert.Equal($"{property}(floors, 5)", Of(Compare(element, "floors", "5", attributes: " matchAction=\"All\"")));
    }

    [Fact]
    public void The_other_operators_and_the_type_of_a_literal()
    {
        Assert.Equal(
            "IsNull(kind)",
            Of("<fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull>")
        );
        Assert.Equal(
            "Equal(floors, 5)",
            Of(
                "<fes:PropertyIsEqualTo><fes:ValueReference>floors</fes:ValueReference><fes:Literal type=\"xs:string\">5</fes:Literal></fes:PropertyIsEqualTo>"
            )
        );
        Assert.Equal(
            "AllOf(Equal(kind, 'a'), Not(Equal(floors, 1)), IsNull(ad))",
            Of(
                $"<fes:And>{Compare("PropertyIsEqualTo", "kind", "a")}<fes:Not>{Compare("PropertyIsEqualTo", "floors", "1")}</fes:Not><fes:PropertyIsNull><fes:ValueReference>ad</fes:ValueReference></fes:PropertyIsNull></fes:And>"
            )
        );
        Assert.Equal(
            "AllOf(GreaterOrEqual(kind, 'a'), LessOrEqual(kind, 'c'))",
            Of(
                "<fes:PropertyIsBetween><fes:ValueReference>kind</fes:ValueReference><fes:LowerBoundary><fes:Literal>a</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>c</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>"
            )
        );
    }

    [Theory]
    [InlineData(
        "<fes:Function name=\"lower\"><fes:ValueReference>kind</fes:ValueReference></fes:Function>",
        "Function"
    )]
    [InlineData(
        "<fes:PropertyIsNil><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNil>",
        "PropertyIsNil"
    )]
    [InlineData("<fes:ResourceId rid=\"parcels.1\"/>", "ResourceId")]
    [InlineData("<fes:Intersects><fes:ValueReference>geom</fes:ValueReference></fes:Intersects>", "Intersects")]
    [InlineData("<fes:Within><fes:ValueReference>geom</fes:ValueReference></fes:Within>", "Within")]
    [InlineData("<fes:DWithin><fes:ValueReference>geom</fes:ValueReference></fes:DWithin>", "DWithin")]
    [InlineData("<fes:During><fes:ValueReference>built</fes:ValueReference></fes:During>", "During")]
    [InlineData("<fes:Sort/>", "Sort")]
    [InlineData(
        "<fes:PropertyIsEqualTo><fes:Function name=\"upper\"><fes:ValueReference>kind</fes:ValueReference></fes:Function><fes:Literal>A</fes:Literal></fes:PropertyIsEqualTo>",
        "Function"
    )]
    [InlineData(
        "<fes:PropertyIsEqualTo><fes:ValueReference>floors</fes:ValueReference><fes:Mul><fes:Literal>2</fes:Literal><fes:Literal>3</fes:Literal></fes:Mul></fes:PropertyIsEqualTo>",
        "Mul"
    )]
    [InlineData(
        "<fes:PropertyIsBetween><fes:ValueReference>floors</fes:ValueReference><fes:LowerBoundary><fes:Sub><fes:Literal>2</fes:Literal><fes:Literal>1</fes:Literal></fes:Sub></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>5</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>",
        "Sub"
    )]
    [InlineData(
        "<fes:Not><fes:And><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull><fes:Div/></fes:And></fes:Not>",
        "Div"
    )]
    public void Every_other_element_is_refused_by_name(string predicate, string element) =>
        AssertIs(NotSupported, Unsupported(element), RefusedOf(predicate));

    [Theory]
    [InlineData(
        "<fes:PropertyIsLessThan><fes:Literal>1</fes:Literal><fes:Literal>2</fes:Literal></fes:PropertyIsLessThan>",
        "PropertyIsLessThan"
    )]
    [InlineData(
        "<fes:PropertyIsNotEqualTo><fes:Literal>a</fes:Literal><fes:Literal>b</fes:Literal></fes:PropertyIsNotEqualTo>",
        "PropertyIsNotEqualTo"
    )]
    public void Two_literals_are_refused(string predicate, string element) =>
        AssertIs(NotSupported, TwoLiterals(element), RefusedOf(predicate));

    /// <summary>The contract has no text for these, so only the code of HTTP and the locator are checked.</summary>
    [Theory]
    [InlineData(
        "<fes:PropertyIsEqualTo><fes:ValueReference>kind</fes:ValueReference><fes:ValueReference>ad</fes:ValueReference></fes:PropertyIsEqualTo>"
    )]
    [InlineData("<fes:PropertyIsEqualTo><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsEqualTo>")]
    [InlineData(
        "<fes:PropertyIsEqualTo><fes:ValueReference>kind</fes:ValueReference><fes:Literal>a</fes:Literal><fes:Literal>b</fes:Literal></fes:PropertyIsEqualTo>"
    )]
    [InlineData("<fes:PropertyIsNull/>")]
    [InlineData("<fes:Not/>")]
    [InlineData(
        "<fes:Not><fes:PropertyIsNull><fes:ValueReference>kind</fes:ValueReference></fes:PropertyIsNull><fes:PropertyIsNull><fes:ValueReference>ad</fes:ValueReference></fes:PropertyIsNull></fes:Not>"
    )]
    [InlineData(
        "<fes:PropertyIsBetween><fes:ValueReference>floors</fes:ValueReference><fes:LowerBoundary><fes:Literal>2</fes:Literal></fes:LowerBoundary></fes:PropertyIsBetween>"
    )]
    [InlineData("")]
    [InlineData("text")]
    public void A_test_without_its_parts_is_refused(string predicate) => RefusedOf(predicate);

    [Theory]
    [InlineData(Gdal, @"a*b.c%d_e\f!*g!.h!!i", @"a%b_c\%d\_e\\f*g.h!i")]
    [InlineData(Qgis, @"\%a\_b\\c%d_é", @"\%a\_b\\c%d_é")]
    [InlineData(" wildCard=\"%\" singleChar=\"#\" escapeChar=\"_\"", "_%_#%#__", @"\%#%_\_")]
    public void Like_keeps_only_the_characters_of_the_filter(string characters, string pattern, string expected) =>
        Assert.Equal(
            $"Like(ad, '{expected}', true)",
            Of(Compare("PropertyIsLike", "ad", pattern, attributes: characters))
        );

    [Theory]
    [InlineData(Gdal, "abc!")]
    [InlineData(Qgis, @"abc\")]
    [InlineData(" wildCard=\"*\" singleChar=\"*\" escapeChar=\"!\"", "a*")]
    [InlineData(" wildCard=\"*\" singleChar=\".\" escapeChar=\"*\"", "a*")]
    [InlineData(" wildCard=\"*\" singleChar=\"!\" escapeChar=\"!\"", "a")]
    [InlineData(" wildCard=\"\" singleChar=\".\" escapeChar=\"!\"", "a")]
    [InlineData(" wildCard=\"**\" singleChar=\".\" escapeChar=\"!\"", "a")]
    [InlineData(" singleChar=\".\" escapeChar=\"!\"", "a")]
    [InlineData(" wildCard=\"*\" escapeChar=\"!\"", "a")]
    [InlineData(" wildCard=\"*\" singleChar=\".\"", "a")]
    public void Like_with_wrong_characters_is_refused(string characters, string pattern) =>
        RefusedOf(Compare("PropertyIsLike", "ad", pattern, attributes: characters));

    [Theory]
    [InlineData("floors")]
    [InlineData("built")]
    [InlineData("geom")]
    public void Like_works_on_text_only(string property) =>
        RefusedOf(Compare("PropertyIsLike", property, "1*", attributes: Gdal));

    [Theory]
    [InlineData("PropertyIsEqualTo", @"Like(kind, 'a\%b\_c\\d', false)")]
    [InlineData("PropertyIsNotEqualTo", @"Not(Like(kind, 'a\%b\_c\\d', false))")]
    public void Without_case_equal_text_becomes_an_escaped_Like(string element, string expected)
    {
        Assert.Equal(expected, Of(Compare(element, "kind", @"a%b_c\d", attributes: " matchCase=\"false\"")));
        Assert.Equal(
            expected,
            Of(Compare(element, "kind", @"a%b_c\d", literalFirst: true, attributes: " matchCase=\"false\""))
        );
    }

    [Theory]
    [InlineData("PropertyIsLessThan")]
    [InlineData("PropertyIsGreaterThan")]
    [InlineData("PropertyIsLessThanOrEqualTo")]
    [InlineData("PropertyIsGreaterThanOrEqualTo")]
    public void Without_case_an_order_of_text_is_not_supported(string element) =>
        Assert.Equal(NotSupported, RefusedOf(Compare(element, "kind", "a", attributes: " matchCase=\"false\"")).Code);

    [Theory]
    [InlineData("PropertyIsEqualTo", "Equal")]
    [InlineData("PropertyIsNotEqualTo", "NotEqual")]
    [InlineData("PropertyIsLessThan", "Less")]
    [InlineData("PropertyIsGreaterThanOrEqualTo", "GreaterOrEqual")]
    public void Case_means_nothing_for_numbers_and_dates(string element, string expected)
    {
        Assert.Equal($"{expected}(floors, 5)", Of(Compare(element, "floors", "5", attributes: " matchCase=\"false\"")));
        Assert.Equal(
            $"{expected}(built, '2020-01-01')",
            Of(Compare(element, "built", "2020-01-01", attributes: " matchCase=\"false\""))
        );
        Assert.Equal($"{expected}(kind, 'a')", Of(Compare(element, "kind", "a", attributes: " matchCase=\"true\"")));
    }

    [Theory]
    [InlineData("kind=a kind=b kind=c", "AnyOf(kind, ['a', 'b', 'c'])")]
    [InlineData("kind=a mapvolt:kind=b", "AnyOf(kind, ['a', 'b'])")]
    [InlineData(
        "kind=a floors=1 floors>3 kind=b floors=2 kind?",
        "Or(AnyOf(kind, ['a', 'b']), AnyOf(floors, [1, 2]), Greater(floors, 3), IsNull(kind))"
    )]
    [InlineData("floors>3 kind=a ad=a kind=b", "Or(Greater(floors, 3), AnyOf(kind, ['a', 'b']), Equal(ad, 'a'))")]
    [InlineData("kind=a kind~b", "Or(Equal(kind, 'a'), Like(kind, 'b', false))")]
    public void Equal_tests_on_one_column_in_an_Or_become_one_list(string tests, string expected) =>
        Assert.Equal(expected, Of($"<fes:Or>{string.Concat(tests.Split(' ').Select(Test))}</fes:Or>"));

    [Fact]
    public void A_balanced_Or_is_joined_and_other_trees_stay()
    {
        Assert.Equal(
            "AnyOf(kind, ['a', 'b', 'c', 'd'])",
            Of(
                $"<fes:Or><fes:Or>{Test("kind=a")}{Test("kind=b")}</fes:Or><fes:Or>{Test("kind=c")}{Test("kind=d")}</fes:Or></fes:Or>"
            )
        );
        Assert.Equal(
            "Or(AnyOf(kind, ['a', 'b']), Equal(floors, 1))",
            Of($"<fes:Or>{Test("kind=a")}<fes:Or>{Test("floors=1")}{Test("kind=b")}</fes:Or></fes:Or>")
        );
        Assert.Equal(
            "Or(Equal(kind, 'a'), Not(AnyOf(kind, ['b', 'c'])))",
            Of($"<fes:Or>{Test("kind=a")}<fes:Not><fes:Or>{Test("kind=b")}{Test("kind=c")}</fes:Or></fes:Not></fes:Or>")
        );
        Assert.Equal(
            "AllOf(Equal(kind, 'a'), Equal(kind, 'b'))",
            Of($"<fes:And>{Test("kind=a")}{Test("kind=b")}</fes:And>")
        );
    }

    /// <summary>column=value, column&gt;value, column~value without case, column? is null.</summary>
    private static string Test(string test) =>
        test.Split('=', '>', '~', '?') switch
        {
            [var column, ""] when test.EndsWith('?') =>
                $"<fes:PropertyIsNull><fes:ValueReference>{column}</fes:ValueReference></fes:PropertyIsNull>",
            [var column, var value] when test.Contains('>') => Compare("PropertyIsGreaterThan", column, value),
            [var column, var value] when test.Contains('~') => Compare(
                "PropertyIsEqualTo",
                column,
                value,
                attributes: " matchCase=\"false\""
            ),
            [var column, var value] => Compare("PropertyIsEqualTo", column, value),
            _ => throw new ArgumentException(test),
        };
}
