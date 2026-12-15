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

/// <summary>The column has one of these values.</summary>
public sealed record AnyOf(string Column, ImmutableArray<object> Values) : RowFilter;

public sealed record IsNull(string Column) : RowFilter;

// The next four come only from a WFS filter, never from `when`. As in SQL, a test on NULL is neither true nor false, so
// Not does not turn it into true.

/// <summary>At least one of them is true. No items: false.</summary>
public sealed record Or(ImmutableArray<RowFilter> Items) : RowFilter;

public sealed record Not(RowFilter Item) : RowFilter;

/// <summary>% is any text, _ is one character, \ takes the meaning from the character behind it.</summary>
public sealed record Like(string Column, string Pattern, bool MatchCase) : RowFilter;

/// <summary>The geometry itself, not only its box, has a point in this box or on its edge. Table units, east first.</summary>
public sealed record InBox(Box Box) : RowFilter;
