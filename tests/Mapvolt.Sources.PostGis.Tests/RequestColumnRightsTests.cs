using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>The inspection finds the columns in every kind of condition, so that a missing right is not found by a client.</summary>
public sealed class RequestColumnRightsTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly RowFilter _depth = new Compare("depth", CompareOperator.Less, 5L);

    public static readonly TheoryData<string, RowFilter> Conditions = new()
    {
        { "depth", new Or([new IsNull("label"), _depth]) },
        { "depth", new Not(_depth) },
        { "depth", new Not(new Or([new AllOf([_depth])])) },
        { "remark", new Like("remark", "r%", true) },
    };

    public ValueTask InitializeAsync() => RightsSchema.CreateAsync();

    public ValueTask DisposeAsync() => RightsSchema.DropAsync();

    [Theory]
    [MemberData(nameof(Conditions), DisableDiscoveryEnumeration = true)]
    public async Task A_column_that_may_not_be_read_is_found_in_every_condition(string column, RowFilter filter)
    {
        await RightsSchema.AllowSchemaAsync();
        await RightsSchema.RunAsync(
            $"{RightsSchema.Berths} GRANT SELECT (berth_no, label, geom) ON berths TO {RightsSchema.Reader};"
        );
        await using var sources = RightsSchema.Sources();
        var layer = RightsSchema.Layer(extent: new Box(0, 0, 20, 20), key: ["berth_no"], filter: filter);

        var error = await RightsSchema.RefuseAsync(sources.Get("city"), layer);

        RightsSchema.AssertDoesNotFit(output, error, "berths", column, "SELECT");
    }
}
