namespace Mapvolt.Sources.PostGis;

/// <summary>The kinds of warnings of an inspection. The order is the order in the log: what matters most comes first.</summary>
public enum InspectionWarning
{
    SchemaWriters,
    SridNotChecked,
    NoSpatialIndex,
    UnreadableColumn,
    KeyNotUnique,
    KeyWithoutOrder,
    NoKey,
    Surface,
    NoExtent,
    NoStatistics,
    Other,
}

/// <summary>Every warning starts with fixed words, after <c>Layer {name}: </c> where the text has that.</summary>
public static class InspectionWarnings
{
    internal const string EveryRole = "every role may";
    internal const string OneRole = "the role ";
    internal const string SomeRoles = "the roles ";
    internal const string SridNotChecked = "The SRID of ";
    internal const string NoSpatialIndex = "No spatial index on ";
    internal const string UnreadableColumn = "the server may not read column ";
    internal const string KeyNotUnique = "No unique index shows that key (";
    internal const string KeyWithoutOrder = "Key (";
    internal const string NoKey = "No key in ";
    internal const string Surface = "Column ";
    internal const string NoExtent = "The extent of ";
    internal const string NoStatistics = "No statistics for ";

    private static readonly (string Start, InspectionWarning Kind)[] _starts =
    [
        (EveryRole, InspectionWarning.SchemaWriters),
        (OneRole, InspectionWarning.SchemaWriters),
        (SomeRoles, InspectionWarning.SchemaWriters),
        (SridNotChecked, InspectionWarning.SridNotChecked),
        (NoSpatialIndex, InspectionWarning.NoSpatialIndex),
        (UnreadableColumn, InspectionWarning.UnreadableColumn),
        (KeyNotUnique, InspectionWarning.KeyNotUnique),
        (KeyWithoutOrder, InspectionWarning.KeyWithoutOrder),
        (NoKey, InspectionWarning.NoKey),
        (Surface, InspectionWarning.Surface),
        (NoExtent, InspectionWarning.NoExtent),
        (NoStatistics, InspectionWarning.NoStatistics),
    ];

    /// <summary>
    /// Only the start of the text counts: names of tables, columns and roles stand further on, and whoever makes them
    /// must not choose the kind. An unknown text is <see cref="InspectionWarning.Other"/>.
    /// </summary>
    public static InspectionWarning KindOf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = text.AsSpan();
        // The name of a layer is the administrator's own.
        if (start.StartsWith("Layer ") && start.IndexOf(": ") is var colon and >= 0)
        {
            start = start[(colon + 2)..];
        }

        foreach (var (words, kind) in _starts)
        {
            if (start.StartsWith(words))
            {
                return kind;
            }
        }

        return InspectionWarning.Other;
    }
}
