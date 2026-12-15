using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Test 16: a literal gets the type of its property, on the layer with one column of each type.</summary>
public sealed class FilterLiteralTests
{
    [Theory]
    [InlineData("boolean", "true", "true")]
    [InlineData("boolean", "1", "true")]
    [InlineData("boolean", "false", "false")]
    [InlineData("boolean", " 0 ", "false")]
    [InlineData("int32", "5", "5")]
    [InlineData("int32", " -7 ", "-7")]
    [InlineData("int32", "-2147483649", "-2147483649")]
    [InlineData("int32", "5.0", "5")]
    [InlineData("int32", "5.000", "5")]
    [InlineData("int32", "-0.0", "0")]
    [InlineData("int32", "2.5", "2.5d")]
    [InlineData("int32", "1e3", "1000")]
    [InlineData("int32", "1.5e1", "15")]
    [InlineData("int64", "9223372036854775807", "9223372036854775807")]
    [InlineData("int64", "-9223372036854775808", "-9223372036854775808")]
    [InlineData("int64", "-0.5", "-0.5d")]
    [InlineData("decimal", "123456789012345678901234567890.123", "'123456789012345678901234567890.123'")]
    [InlineData("decimal", " 2.50 ", "'2.50'")]
    [InlineData("decimal", "-1e3", "'-1e3'")]
    [InlineData("double", "2.5", "'2.5'")]
    [InlineData("double", " 1E-300 ", "'1E-300'")]
    [InlineData("text", " a b ", "' a b '")]
    [InlineData("text", "5", "'5'")]
    [InlineData("date", " 2020-01-01 ", "'2020-01-01'")]
    [InlineData("date", "2020-01-01T00:00:00", "'2020-01-01T00:00:00'")]
    [InlineData("time", "10:30:00", "'10:30:00'")]
    [InlineData("local", "2026-01-01 10:30:00", "'2026-01-01 10:30:00'")]
    [InlineData("instant", "2026-12-14T10:00:00+03:00", "'2026-12-14T10:00:00+03:00'")]
    public void A_literal_takes_the_type_of_its_property(string column, string literal, string value)
    {
        Assert.Equal($"Equal({column}, {value})", Of(Compare("PropertyIsEqualTo", column, literal), "samples"));
        Assert.Equal(
            $"Equal({column}, {value})",
            Of(Compare("PropertyIsEqualTo", column, literal, literalFirst: true), "samples")
        );
    }

    /// <summary>The contract has no text for these, so only the code of HTTP and the locator are checked.</summary>
    [Theory]
    [InlineData("boolean", "yes")]
    [InlineData("boolean", "True")]
    [InlineData("boolean", "2")]
    [InlineData("boolean", "")]
    [InlineData("int32", "abc")]
    [InlineData("int32", "")]
    [InlineData("int32", "NaN")]
    [InlineData("int32", "Infinity")]
    [InlineData("int32", "1e400")]
    [InlineData("int32", "0x10")]
    [InlineData("int32", "5,0")]
    [InlineData("int32", "1 2")]
    [InlineData("int32", "٤")]
    [InlineData("int64", "-")]
    [InlineData("int32", "99999999999999999999")]
    [InlineData("int64", "9223372036854775808")]
    [InlineData("int64", "-9223372036854775809")]
    [InlineData("int64", "1e19")]
    [InlineData("int64", "5.00000000000000001")]
    [InlineData("int64", "9007199254740993.5")]
    [InlineData("decimal", "abc")]
    [InlineData("decimal", "")]
    [InlineData("decimal", "1,5")]
    [InlineData("decimal", "12abc")]
    [InlineData("decimal", "1 2")]
    [InlineData("double", "abc")]
    [InlineData("double", "")]
    public void A_literal_that_is_no_value_of_its_type_is_refused(string column, string literal) =>
        RefusedOf(Compare("PropertyIsEqualTo", column, literal), "samples");

    [Theory]
    [InlineData("duration")]
    [InlineData("bytes")]
    [InlineData("json")]
    [InlineData("geom")]
    public void Some_types_can_only_be_tested_for_null(string column)
    {
        Assert.Equal(
            $"IsNull({column})",
            Of($"<fes:PropertyIsNull><fes:ValueReference>{column}</fes:ValueReference></fes:PropertyIsNull>", "samples")
        );
        string[] tests =
        [
            Compare("PropertyIsEqualTo", column, "1"),
            Compare("PropertyIsLessThan", column, "1", literalFirst: true),
            Compare("PropertyIsLike", column, "1*", attributes: " wildCard=\"*\" singleChar=\".\" escapeChar=\"!\""),
            $"<fes:PropertyIsBetween><fes:ValueReference>{column}</fes:ValueReference><fes:LowerBoundary><fes:Literal>1</fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>2</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>",
        ];
        Assert.All(tests, test => Assert.Equal(NotComparable(column), RefusedOf(test, "samples").Message));
    }

    [Fact]
    public void The_bounds_of_Between_take_the_type_too() =>
        Assert.Equal(
            "AllOf(GreaterOrEqual(int32, 2), LessOrEqual(int32, 5.5d))",
            Of(
                "<fes:PropertyIsBetween><fes:ValueReference>int32</fes:ValueReference><fes:LowerBoundary><fes:Literal> 2 </fes:Literal></fes:LowerBoundary><fes:UpperBoundary><fes:Literal>5.5</fes:Literal></fes:UpperBoundary></fes:PropertyIsBetween>",
                "samples"
            )
        );
}
