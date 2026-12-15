using static Mapvolt.Protocols.Wfs.Tests.Filters;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>A number of a literal reaches the source exactly, or it is refused as a wrong literal.</summary>
public sealed class FilterExactValueTests
{
    /// <summary>A whole number stays whole, also with a point or an exponent, so no digit goes through a double.</summary>
    [Theory]
    [InlineData("int64", "9007199254740993.0", "9007199254740993")]
    [InlineData("int64", "90071992547409.93e2", "9007199254740993")]
    [InlineData("int64", "9007199254740993E0", "9007199254740993")]
    [InlineData("int64", "-9223372036854775808.000", "-9223372036854775808")]
    [InlineData("int32", "15e-1", "1.5d")]
    [InlineData("int32", "-0.25", "-0.25d")]
    public void A_whole_number_is_exact_and_a_real_fraction_stays(string column, string literal, string value) =>
        Assert.Equal($"Equal({column}, {value})", Of(Compare("PropertyIsEqualTo", column, literal), "samples"));

    /// <summary>
    /// A fraction that the double loses would find the whole number next to it. A whole number beyond the range of
    /// a long can only reach a bigint column through a double, where 2^63 equals the largest bigint.
    /// </summary>
    [Theory]
    [InlineData("int64", "5.00000000000000001")]
    [InlineData("int64", "9007199254740992.5")]
    [InlineData("int64", "1e-400")]
    [InlineData("int64", "9223372036854775808.0")]
    [InlineData("int64", "-9223372036854775809")]
    [InlineData("int32", "1e19")]
    [InlineData("int32", "1e999999999999")]
    [InlineData("decimal", "1e400")]
    [InlineData("decimal", "-1e400")]
    [InlineData("decimal", "1e-400")]
    [InlineData("double", "1E309")]
    [InlineData("double", "0.1e-330")]
    [InlineData("double", "-1e-400")]
    public void A_number_that_cannot_arrive_exactly_is_a_wrong_literal(string column, string literal)
    {
        var error = RefusedOf(Compare("PropertyIsEqualTo", column, literal), "samples");

        Assert.Equal(Invalid, error.Code);
        Assert.StartsWith($"FILTER compares property '{column}' with '{literal}', which is not ", error.Message);
    }

    [Theory]
    [InlineData("decimal", "0e-400", "'0e-400'")]
    [InlineData("double", "-0.0e999", "'-0.0e999'")]
    [InlineData("double", "1e-300", "'1e-300'")]
    [InlineData("decimal", "1e300", "'1e300'")]
    public void Zero_and_numbers_in_range_pass_as_written(string column, string literal, string value) =>
        Assert.Equal($"Equal({column}, {value})", Of(Compare("PropertyIsEqualTo", column, literal), "samples"));
}
