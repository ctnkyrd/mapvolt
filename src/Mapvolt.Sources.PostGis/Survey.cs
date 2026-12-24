using System.Collections.Immutable;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis;

/// <param name="Schema">One schema with its exact name. Null: all.</param>
public sealed record SurveyOptions(string? Schema = null)
{
    public int MostTables { get; init; } = 5_000;

    /// <summary>Tables that are checked at the same time, each on one connection.</summary>
    public int Parallel { get; init; } = 4;

    /// <summary>For one table with all its columns, a look for a new connection and a second try.</summary>
    public TimeSpan TableTime { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan TotalTime { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// The tables and views with a geometry or geography column, by schema and name as PostgreSQL sorts them, and the
/// number of the others. Wide rights: the user can become a role that reads closed tables or rows.
/// </summary>
public sealed record Survey(ImmutableArray<SurveyedTable> Tables, int WithoutGeometry, bool WideRights)
{
    /// <summary>The partitions in the surveyed schemas. None of them is in <c>Tables</c> or <c>WithoutGeometry</c>.</summary>
    public int Partitions { get; init; }
}

/// <summary>Has <c>Facts</c>, or else a <c>Problem</c>. Every name is raw, except <c>QuotedName</c>, which is SQL.</summary>
/// <param name="OtherGeometries">
/// All other geometry columns that the user may read, in table order, also surfaces and other SRIDs. Never geography.
/// </param>
/// <param name="SridFromRows">The SRID of the facts, if the column does not declare it.</param>
/// <param name="Facts"><c>Columns</c> is always empty here, see <c>KeyCandidates</c>, and so are the warnings.</param>
/// <param name="RightsOnColumns">The user may read single columns only.</param>
/// <param name="KeyCandidates">With facts: the first readable columns of integers and texts, at most 6.</param>
public sealed record SurveyedTable(
    string Schema,
    string Name,
    string QuotedName,
    string Geometry,
    ImmutableArray<string> OtherGeometries,
    int? SridFromRows,
    LayerFacts? Facts,
    TableProblem? Problem,
    bool RightsOnColumns,
    bool RowSecurity,
    string PostGisSchema,
    ImmutableArray<string> KeyCandidates
)
{
    /// <summary>With facts: <c>spatial_ref_sys</c> did not confirm that the SRID is the EPSG code of that number.</summary>
    public bool SridNotChecked { get; init; }
}

/// <summary>The text is ours and never holds a message of the database. Only <c>OtherSrid</c> has an SRID.</summary>
public sealed record TableProblem(TableProblemKind Kind, string Text, int? Srid = null);

public enum TableProblemKind
{
    OtherSrid,
    Geography,
    NoSrid,
    NoRight,
    Name,
    Surface,
    TimedOut,
    Other,
}

/// <summary>Why there is no survey, after how many of the tables. The inner exception can hold text of the driver.</summary>
public sealed class SurveyException(SurveyStop reason, int done = 0, int total = 0, Exception? inner = null)
    : Exception(null, inner)
{
    public SurveyStop Reason => reason;
    public int Done => done;
    public int Total => total;
}

public enum SurveyStop
{
    NoValue,
    NotAConnection,
    LoginRefused,
    NoDatabase,
    NoAnswer,
    Pooler,
    TooManyConnections,
    ListingTooSlow,
    ListingFailed,
    ConnectionLost,
    ConnectionFailed,
    PowerfulUser,
    NoSchema,
    NoPostGis,
    TooManyTables,
    TooManyColumns,
}
