using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis;

/// <summary>What the reader may use. The defaults are those of section 6 of the design.</summary>
public sealed record PostGisLimits
{
    /// <summary>Longest time of one statement and longest wait for a free connection. PostgreSQL gets it as <c>statement_timeout</c>.</summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Connections per database: twice the cores, between 8 and 32.</summary>
    public int MaxConnections { get; init; } = Math.Clamp(2 * Environment.ProcessorCount, 8, 32);

    /// <summary>The exact extent of a table is computed up to this number of rows.</summary>
    public long ExactExtentRows { get; init; } = 250_000;

    /// <summary>The largest single geometry, as the database sends it.</summary>
    public int MaxGeometryBytes { get; init; } = 128 * 1024 * 1024;

    public static PostGisLimits From(LimitSettings limits) => new() { Deadline = limits.Deadline };
}
