using System.Globalization;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;
using Mapvolt.Testing;
using Npgsql;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// A connection of the test login without the settings of a source and without a pool, so that the statements of the
/// product run under a search path that the test chooses. The path is set after the connection is open: the driver
/// loads its types before that, so its own queries never see it.
/// </summary>
internal static class RawConnection
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="searchPath">Null: the default path of the database.</param>
    public static async Task<NpgsqlConnection> OpenAsync(string? searchPath)
    {
        var text = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString()) { Pooling = false };
        var connection = new NpgsqlConnection(text.ConnectionString);
        await connection.OpenAsync(Ct);
        if (searchPath is not null)
        {
            await using var set = new NpgsqlCommand($"SET search_path = {searchPath}", connection);
            await set.ExecuteNonQueryAsync(Ct);
        }

        return connection;
    }

    /// <summary>What a question gives on a new connection: its answer, or the code and text of the error.</summary>
    public static async Task<string> AnswerAsync(string? searchPath, Func<NpgsqlConnection, Task<string>> ask)
    {
        await using var connection = await OpenAsync(searchPath);
        try
        {
            return await ask(connection);
        }
        catch (PostgresException error)
        {
            return $"error {error.SqlState}: {error.MessageText}";
        }
        catch (MapvoltException error) when (error.InnerException is PostgresException postgres)
        {
            return $"error {postgres.SqlState}: {postgres.MessageText}";
        }
    }

    /// <summary>The rows of a built statement, one line each. A map has no order, so its lines are sorted.</summary>
    public static async Task<string> RowsAsync(NpgsqlConnection connection, MapQuery built, bool sorted)
    {
        await using var command = new NpgsqlCommand(built.Sql, connection);
        foreach (var value in built.Values)
        {
            command.Parameters.Add(value.Clone());
        }

        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var values = new string[reader.FieldCount];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = reader.IsDBNull(i) ? "NULL" : Show(reader.GetValue(i));
            }

            lines.Add(string.Join(" | ", values));
        }

        if (sorted)
        {
            lines.Sort(StringComparer.Ordinal);
        }

        return $"{lines.Count} rows\n" + string.Join('\n', lines);
    }

    /// <summary>The plan of a built statement, with its values.</summary>
    public static async Task<string> PlanAsync(NpgsqlConnection connection, MapQuery built)
    {
        await using var command = new NpgsqlCommand("EXPLAIN " + built.Sql, connection);
        foreach (var value in built.Values)
        {
            command.Parameters.Add(value.Clone());
        }

        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            lines.Add(reader.GetString(0));
        }

        return string.Join('\n', lines);
    }

    private static string Show(object value) =>
        value switch
        {
            byte[] bytes => Convert.ToHexString(bytes),
            Array array => "{" + string.Join(",", array.Cast<object>().Select(Show)) + "}",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
}
