using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>A statement under construction: text with $1, $2 ... and the typed values that belong to it.</summary>
internal sealed class SqlText
{
    private readonly StringBuilder _text = new();
    private readonly List<NpgsqlParameter> _values = [];

    public IReadOnlyList<NpgsqlParameter> Values => _values;

    public SqlText Add(string sql)
    {
        _text.Append(sql);
        return this;
    }

    /// <summary>Adds a value. Values never become part of the text.</summary>
    public SqlText Value(object value, NpgsqlDbType type) => Add(Parameter(value, type));

    /// <summary>The name of a new parameter, for a value that the text uses more than once.</summary>
    public string Parameter(object value, NpgsqlDbType type)
    {
        _values.Add(new NpgsqlParameter { Value = value, NpgsqlDbType = type });
        return "$" + _values.Count.ToString(CultureInfo.InvariantCulture);
    }

    public override string ToString() => _text.ToString();
}
