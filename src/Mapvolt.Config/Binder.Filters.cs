using System.Collections.Immutable;
using System.Globalization;
using Mapvolt.Core;

namespace Mapvolt.Config;

/// <summary>The syntax of <c>when</c> and <c>filter</c>. Both go through here.</summary>
internal sealed partial class Binder
{
    private const int MaxListedValues = 1000; // [estimate]
    private const int MostDecimals = 28;
    private const string LargestNumber = "7.9e28";

    private static readonly (string Name, CompareOperator Value)[] Operators =
    [
        ("eq", CompareOperator.Equal),
        ("ne", CompareOperator.NotEqual),
        ("gt", CompareOperator.Greater),
        ("gte", CompareOperator.GreaterOrEqual),
        ("lt", CompareOperator.Less),
        ("lte", CompareOperator.LessOrEqual),
    ];

    /// <summary>
    /// <c>{ column: value }</c>, <c>{ column: [a, b] }</c>, <c>{ column: null }</c> and
    /// <c>{ column: { gte: 1, lt: 5 } }</c>. Several conditions are joined by "and", in a fixed order, so that
    /// two writings of the same condition are equal.
    /// </summary>
    private RowFilter? BindFilter(Node node, string path, List<ColumnUse> uses)
    {
        if (node.Broken)
        {
            return null;
        }

        if (node is not MappingNode mapping || mapping.Entries.Count == 0)
        {
            Bad(
                node,
                path,
                "is not a condition",
                "Write { column: value }, { column: [a, b] }, { column: null } or { column: { gte: 1, lt: 5 } }. Several columns are joined by \"and\"."
            );
            return null;
        }

        var items = new List<RowFilter>();
        foreach (var entry in mapping.Entries)
        {
            var column = entry.Key.Value;
            var columnPath = $"{path}.{Display.Clip(column)}";
            if (TooLong(column) || column.Any(char.IsControl))
            {
                Bad(
                    entry.Key,
                    columnPath,
                    "is not a column name",
                    "Write the name of a column: at most 63 bytes in UTF-8, without control characters."
                );
                continue;
            }

            BindCondition(column, columnPath, entry, uses, items);
        }

        if (items.Count == 0)
        {
            return null;
        }

        if (items.Count == 1)
        {
            return items[0];
        }

        items.Sort((a, b) => string.CompareOrdinal(Canonical.Filter(a), Canonical.Filter(b)));
        return new AllOf([.. items]);
    }

    private void BindCondition(string column, string path, Entry entry, List<ColumnUse> uses, List<RowFilter> items)
    {
        var value = entry.Value;
        if (value.Broken)
        {
            return;
        }

        switch (value)
        {
            case ScalarNode scalar:
                switch (Scalars.Classify(scalar, out var boolean, out var integer, out var number))
                {
                    case ScalarKind.Null:
                        items.Add(new IsNull(column));
                        uses.Add(new ColumnUse(column, path, entry.Key.At, UseKind.IsNull, default, null));
                        break;
                    default:
                        if (Typed(scalar, path) is not { } typed)
                        {
                            break;
                        }

                        items.Add(new Compare(column, CompareOperator.Equal, typed));
                        uses.Add(
                            new ColumnUse(
                                column,
                                path,
                                entry.Key.At,
                                UseKind.Compare,
                                CompareOperator.Equal,
                                typed,
                                scalar.At
                            )
                        );
                        break;
                }

                break;
            case SequenceNode sequence:
                BindList(column, path, entry.Key.At, sequence, uses, items);
                break;
            case MappingNode mapping:
                BindOperators(column, path, entry.Key.At, mapping, uses, items);
                break;
        }
    }

    private void BindList(
        string column,
        string path,
        Position keyAt,
        SequenceNode sequence,
        List<ColumnUse> uses,
        List<RowFilter> items
    )
    {
        if (sequence.Items.Count is 0 or > MaxListedValues)
        {
            errors.Add(
                sequence.At,
                path,
                $"{path}: the list has {sequence.Items.Count:N0} values. Write 1 to {MaxListedValues:N0} values, or use a view for more."
            );
            return;
        }

        var values = ImmutableArray.CreateBuilder<object>();
        var ok = true;
        foreach (var item in sequence.Items)
        {
            if (item is ScalarNode scalar && Scalars.Classify(scalar, out _, out _, out _) != ScalarKind.Null)
            {
                if (Typed(scalar, path) is not { } typed)
                {
                    ok = false;
                    continue;
                }

                values.Add(typed);
                uses.Add(new ColumnUse(column, path, keyAt, UseKind.Compare, CompareOperator.Equal, typed, scalar.At));
            }
            else if (!item.Broken)
            {
                Bad(
                    item,
                    path,
                    "is not a value of a list",
                    "Write plain values in the list. For NULL write { column: null }."
                );
                ok = false;
            }
        }

        if (ok)
        {
            items.Add(new AnyOf(column, values.ToImmutable()));
        }
    }

    private void BindOperators(
        string column,
        string path,
        Position keyAt,
        MappingNode mapping,
        List<ColumnUse> uses,
        List<RowFilter> items
    )
    {
        var names = Operators.Select(o => o.Name).ToArray();
        if (Open(mapping, path, names) is not { } section)
        {
            return;
        }

        if (mapping.Entries.Count == 0)
        {
            errors.Add(
                mapping.At,
                path,
                $"{path}: no comparison. Write one or more of {Display.Join(names)}, for example {{ gte: 1, lt: 5 }}."
            );
            return;
        }

        foreach (var (name, op) in Operators)
        {
            if (section.Get(name) is not { } operand)
            {
                continue;
            }

            var operandPath = section.PathOf(name);
            if (operand is not ScalarNode scalar || Scalars.Classify(scalar, out _, out _, out _) == ScalarKind.Null)
            {
                if (!operand.Broken)
                {
                    Bad(
                        operand,
                        operandPath,
                        "is not a value",
                        "Write one number, text or true/false. To test for NULL write { column: null }; a comparison with NULL is never true."
                    );
                }

                continue;
            }

            if (Typed(scalar, operandPath) is not { } typed)
            {
                continue;
            }

            if (typed is bool && op is not (CompareOperator.Equal or CompareOperator.NotEqual))
            {
                Bad(
                    operand,
                    operandPath,
                    "cannot be ordered",
                    "Use eq or ne for true and false, and a number or text for gt, gte, lt and lte."
                );
                continue;
            }

            items.Add(new Compare(column, op, typed));
            uses.Add(new ColumnUse(column, operandPath, keyAt, UseKind.Compare, op, typed, scalar.At));
        }
    }

    /// <summary>
    /// The value with its YAML type: <c>"1"</c> is text, <c>1</c> is a number, <c>true</c> is a boolean. Null after an
    /// error for a number that a source could not send exactly.
    /// </summary>
    private object? Typed(ScalarNode scalar, string path)
    {
        switch (Scalars.Classify(scalar, out var boolean, out var integer, out var number))
        {
            case ScalarKind.Bool:
                return boolean;
            case ScalarKind.Int:
                return integer;
            case ScalarKind.Float when !IsExact(scalar.Value):
                Bad(
                    scalar,
                    path,
                    "cannot be compared exactly",
                    $"Write a number from -{LargestNumber} to {LargestNumber} with at most {MostDecimals} digits after the point. PostgreSQL would compare a numeric column with it as a double, and one row beyond a double would end every map of the layer."
                );
                return null;
            case ScalarKind.Float:
                return number;
            default:
                return scalar.Value;
        }
    }

    /// <summary>
    /// Within the range of a decimal, rounded down to 7.9e28, and at most 28 digits after the point. Zeros at the end
    /// count for nothing: 0.50 has one digit after the point. The text is a YAML float, which Scalars checked.
    /// </summary>
    private static bool IsExact(string text)
    {
        var at = text.IndexOfAny(['e', 'E']);
        var power =
            at < 0 ? 0
            : int.TryParse(text.AsSpan(at + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var p)
                ? p
            : int.MaxValue / 2;
        var mantissa = (at < 0 ? text : text[..at]).TrimStart('+', '-');
        var point = mantissa.IndexOf('.');
        var fraction = point < 0 ? "" : mantissa[(point + 1)..];
        var digits = ((point < 0 ? mantissa : mantissa[..point]) + fraction).TrimStart('0');
        var significant = digits.TrimEnd('0');
        if (significant.Length == 0)
        {
            return true;
        }

        // The value is significant * 10^last, and its first digit stands at 10^(first).
        var last = (long)power - fraction.Length + (digits.Length - significant.Length);
        var first = last + significant.Length - 1;
        return last >= -MostDecimals && (first < 28 || (first == 28 && AtMost79(significant)));
    }

    /// <summary>The leading digits, without zeros at the end, of a number from 1e28 to 7.9e28.</summary>
    private static bool AtMost79(string significant)
    {
        var head = string.CompareOrdinal(significant.PadRight(2, '0')[..2], "79");
        return head < 0 || (head == 0 && significant.Length <= 2);
    }
}
