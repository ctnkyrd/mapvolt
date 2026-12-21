using System.Text;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.ValueAnswers;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Long numbers that have the form of their type (section 10 of the specification). The limit of numeric counts the
/// digits before the point, not the sign; double has no limit on digits, only on its value.
/// </summary>
public sealed class LongNumberFormTests
{
    private static readonly string _most = new('9', FormLimits.DecimalDigits);
    private static readonly string _e300 = "1" + new string('0', 300); // 1e300 is finite

    public static TheoryData<AttributeType, string> Fitting =>
        new()
        {
            { AttributeType.Decimal, "-" + _most },
            { AttributeType.Decimal, "-" + _most + ".5" },
            { AttributeType.Double, _e300 },
            { AttributeType.Double, "-" + _e300 },
            { AttributeType.Double, _e300 + ".5" },
        };

    public static TheoryData<AttributeType, string> NotFitting =>
        new() { { AttributeType.Decimal, "-" + _most + "9" }, { AttributeType.Double, _e300 + new string('0', 9) } };

    [Theory]
    [MemberData(nameof(Fitting))]
    public void A_long_number_in_the_form_of_its_type_is_written_as_it_is(AttributeType type, string value)
    {
        var input = Encoding.UTF8.GetBytes(value);

        AssertRaw(GeoJson(type, input).Value, value);
        AssertText(Gml(type, input), input);
    }

    [Theory]
    [MemberData(nameof(NotFitting))]
    public void A_number_past_the_limit_of_its_type_is_null_and_has_no_element(AttributeType type, string value)
    {
        var input = Encoding.UTF8.GetBytes(value);

        Assert.Equal(System.Text.Json.JsonValueKind.Null, GeoJson(type, input).Value.ValueKind);
        Assert.Null(Gml(type, input));
    }
}
