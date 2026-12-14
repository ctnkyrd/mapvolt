using System.Text;

namespace Mapvolt.Sources.PostGis.Tables;

/// <summary>Names of the database in SQL, always quoted, and the table name of the document.</summary>
internal static class SqlName
{
    public static string Quote(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>
    /// <c>schema.table</c> or <c>table</c>, exactly as the database spells it: capital letters count. A name that
    /// contains a dot is written in double quotes, as in SQL. False: the text is neither.
    /// </summary>
    public static bool TryParseTable(string text, out string? schema, out string table)
    {
        (schema, table) = (null, "");
        var parts = new List<string>(2);
        var part = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0')
            {
                return false;
            }

            if (quoted && c == '"' && i + 1 < text.Length && text[i + 1] == '"')
            {
                part.Append('"');
                i++;
            }
            else if (c == '"' && (quoted || part.Length == 0))
            {
                quoted = !quoted;
                if (!quoted && i + 1 < text.Length && text[i + 1] != '.')
                {
                    return false;
                }
            }
            else if (c == '.' && !quoted)
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else
            {
                part.Append(c);
            }
        }

        parts.Add(part.ToString());
        if (quoted || parts.Count > 2 || parts.Contains(""))
        {
            return false;
        }

        (schema, table) = parts.Count == 2 ? (parts[0], parts[1]) : (null, parts[0]);
        return true;
    }
}
