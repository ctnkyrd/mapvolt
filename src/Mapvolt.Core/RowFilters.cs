using System.Collections.Immutable;

namespace Mapvolt.Core;

// parsed `when`; the source turns it into SQL with parameters typed by the column
public enum CompareOperator
{
    Equal,
    NotEqual,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual,
}

/// <summary>Parsed `when` or FES filter.</summary>
public abstract record RowFilter;

public sealed record AllOf(ImmutableArray<RowFilter> Items) : RowFilter;

public sealed record Compare(string Column, CompareOperator Operator, object Value) : RowFilter; // string, long, double, bool

public sealed record AnyOf(string Column, ImmutableArray<object> Values) : RowFilter;

public sealed record IsNull(string Column) : RowFilter;
