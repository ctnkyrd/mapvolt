using System.Data;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Which column of a result does not have the type that the reader takes apart by itself. It is asked of the row
/// description that the driver has already read, before the first row, and costs no memory. The statements are
/// literals, so no table is needed. The first two columns stand for the geometry and the rule.
/// </summary>
public sealed class ColumnTypeCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Lead = "NULL::bytea, 0";

    public static TheoryData<string, string, int> Cases =>
        new()
        {
            { "1::int2", "Integer", -1 },
            { "1::int4", "Integer", -1 },
            { "1::int8", "Integer", -1 },
            { "'1'::text", "Integer", 2 },
            { "1::numeric", "Integer", 2 },
            { "1::oid", "Integer", 2 },
            { "'(0,1)'::tid", "Place", -1 },
            { "1::int4", "Place", 2 },
            { "'(0,1)'::tid, 1::oid", "PlaceInPartition", -1 },
            { "'(0,1)'::tid, 1::int4", "PlaceInPartition", 3 },
            { "1::int4, 1::oid", "PlaceInPartition", 2 },
        };

    /// <summary>A reader placed on the result, before its first row, as the session has it.</summary>
    private static async Task<(NpgsqlConnection Connection, NpgsqlCommand Command, NpgsqlDataReader Reader)> OpenAsync(
        string sql
    )
    {
        var connection = new NpgsqlConnection(TestDatabase.ConnectionString());
        await connection.OpenAsync(Ct);
        var command = new NpgsqlCommand(sql, connection);
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, Ct);
        return (connection, command, reader);
    }

    private static async Task CloseAsync(
        (NpgsqlConnection Connection, NpgsqlCommand Command, NpgsqlDataReader Reader) open
    )
    {
        await open.Reader.DisposeAsync();
        await open.Command.DisposeAsync();
        await open.Connection.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_first_column_with_another_type_is_found_before_the_first_row(
        string columns,
        string key,
        int expected
    )
    {
        var open = await OpenAsync($"SELECT {Lead}, {columns}");
        try
        {
            Assert.Equal(expected, ReadSession.Misfit(open.Reader, Enum.Parse<SortKey>(key)));
            Assert.True(await open.Reader.ReadAsync(Ct), "the row is still there after the check");
        }
        finally
        {
            await CloseAsync(open);
        }
    }

    /// <summary>The second statement of a batch is checked after the reader moved on to it.</summary>
    [Fact]
    public async Task The_result_of_a_later_statement_is_checked_after_the_reader_moved_on_to_it()
    {
        var open = await OpenAsync($"SELECT {Lead}, 1::int4; SELECT {Lead}, '1'::text");
        try
        {
            Assert.Equal(-1, ReadSession.Misfit(open.Reader, SortKey.Integer));
            Assert.True(await open.Reader.NextResultAsync(Ct));
            Assert.Equal(2, ReadSession.Misfit(open.Reader, SortKey.Integer));
        }
        finally
        {
            await CloseAsync(open);
        }
    }

    /// <summary>A statement of one column: any look at the third one would throw.</summary>
    [Theory]
    [InlineData("Text")]
    [InlineData("Geometry")]
    [InlineData("None")]
    public async Task Keys_whose_bytes_are_not_taken_apart_never_look_at_the_reader(string key)
    {
        var open = await OpenAsync("SELECT 1");
        try
        {
            Assert.Equal(-1, ReadSession.Misfit(open.Reader, Enum.Parse<SortKey>(key)));
        }
        finally
        {
            await CloseAsync(open);
        }
    }

    [Theory]
    [InlineData("'(0,1)'::tid, 1::oid", "PlaceInPartition")]
    [InlineData("1::int4", "Integer")]
    public async Task The_check_allocates_nothing(string columns, string name)
    {
        var key = Enum.Parse<SortKey>(name);
        var open = await OpenAsync($"SELECT {Lead}, {columns}");
        try
        {
            Assert.Equal(-1, ReadSession.Misfit(open.Reader, key)); // the first call may set something up

            var before = GC.GetAllocatedBytesForCurrentThread();
            var misfits = 0;
            for (var call = 0; call < 1000; call++)
            {
                misfits += ReadSession.Misfit(open.Reader, key) + 1;
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal((0, 0L), (misfits, allocated));
        }
        finally
        {
            await CloseAsync(open);
        }
    }
}
