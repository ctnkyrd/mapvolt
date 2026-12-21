using System.Text.RegularExpressions;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// Reads PostgreSQL text far enough to check how it names what it runs. Every function, operator, type and table
/// names its schema. PostGIS is called with exact types and its full arity. No form hides an operator. A column
/// whose type is not PostgreSQL's own is never cast to text. SET only widens the search path for one read only
/// transaction. Each finding is one line that starts with the kind of rule it breaks.
/// </summary>
internal static partial class SqlRules
{
    private enum Kind
    {
        Word,
        Name,
        Text,
        Number,
        Parameter,
        Operator,
        Mark,
    }

    private sealed record Token(Kind Kind, string Text, int Line)
    {
        public string Up => Kind == Kind.Word ? Text.ToUpperInvariant() : "";

        /// <summary>The name as the database folds it.</summary>
        public string Folded => Kind == Kind.Word ? Text.ToLowerInvariant() : Text;

        public bool IsName => Kind == Kind.Name || (Kind == Kind.Word && !_keywords.Contains(Up));

        public bool Is(string text) => (Kind is Kind.Mark or Kind.Operator && Text == text) || Up == text;
    }

    /// <summary>Measured on PostGIS 3.7.0: the arguments and the result of every function that Mapvolt may call.</summary>
    private static readonly Dictionary<string, (string[] Arguments, string Returns)> _postGis = new()
    {
        ["st_astwkb"] = (["geometry", "int4", "int4", "int4", "bool", "bool"], "bytea"),
        ["st_asbinary"] = (["geometry"], "bytea"),
        ["st_makeenvelope"] = (["float8", "float8", "float8", "float8", "int4"], "geometry"),
        ["st_force2d"] = (["geometry"], "geometry"),
        ["st_envelope"] = (["geometry"], "geometry"),
        ["st_curvetoline"] = (["geometry", "float8", "int4", "int4"], "geometry"),
        ["st_geometrytype"] = (["geometry"], "text"),
        ["st_npoints"] = (["geometry"], "int4"),
        ["st_srid"] = (["geometry"], "int4"),
        ["st_collectionextract"] = (["geometry", "int4"], "geometry"),
        ["st_setsrid"] = (["geometry", "int4"], "geometry"),
        ["st_collect"] = (["geometry[]"], "geometry"),
        ["st_intersects"] = (["geometry", "geometry"], "bool"),
        ["st_extent"] = (["geometry"], "box2d"),
        ["st_estimatedextent"] = (["text", "text", "text"], "box2d"),
        ["st_xmin"] = (["box3d"], "float8"),
        ["st_ymin"] = (["box3d"], "float8"),
        ["st_xmax"] = (["box3d"], "float8"),
        ["st_ymax"] = (["box3d"], "float8"),
    };

    private static readonly HashSet<string> _postGisOperators = ["&&", "@"];
    private static readonly HashSet<string> _postGisTypes = ["geometry", "geography", "box2d", "box3d"];

    /// <summary>Words before a parenthesis that are grammar, not a function.</summary>
    private static readonly HashSet<string> _grammar = Words(
        "SELECT FROM WHERE AND OR NOT ON JOIN LATERAL THEN ELSE WHEN BY AS IN ANY ALL SOME EXISTS COALESCE GREATEST "
            + "LEAST ROW ARRAY VALUES FILTER OVER EXPLAIN LIMIT OFFSET DISTINCT UNION INTERSECT EXCEPT USING NULLIF "
            + "WITH CASE HAVING"
    );

    private static readonly HashSet<string> _keywords =
    [
        .. _grammar,
        .. Words(
            "NULL TRUE FALSE IS END AT TIME ZONE ASC DESC NULLS FIRST LAST CROSS LEFT RIGHT INNER OUTER FULL GROUP "
                + "ORDER RECURSIVE ORDINALITY CURRENT_USER FORMAT JSON BEGIN READ ONLY COMMIT ROLLBACK SET RESET "
                + "LOCAL LIKE ILIKE BETWEEN SIMILAR TO ESCAPE NATURAL OPERATOR"
        ),
    ];

    /// <summary>Words that end the operand of an OPERATOR form, because they bind less.</summary>
    private static readonly HashSet<string> _bindLess = Words(
        "AND OR NOT WHEN THEN ELSE END CASE SELECT FROM WHERE ON JOIN AS ORDER GROUP BY LIMIT OFFSET IS HAVING "
            + "UNION FILTER WITH ASC DESC NULLS LATERAL CROSS LEFT INNER IN LIKE ILIKE BETWEEN"
    );

    private static readonly HashSet<string> _commands = Words("BEGIN COMMIT ROLLBACK SET RESET");

    /// <param name="sql">One or more statements, separated by semicolons or, for BEGIN, SET and COMMIT, by lines.</param>
    /// <param name="postGis">The schema of PostGIS as the database spells it.</param>
    /// <param name="parameters">The PostgreSQL type of $1, $2 ..., such as int4, where it is known.</param>
    /// <param name="outsideCatalog">Columns whose type, after its domains, is not in pg_catalog.</param>
    public static List<string> Check(
        string sql,
        string? postGis,
        IReadOnlyDictionary<int, string> parameters,
        IReadOnlySet<string> outsideCatalog
    )
    {
        var (found, readOnly) = (new List<string>(), false);
        foreach (var statement in Statements(Tokens(sql, found)))
        {
            new Statement(statement, postGis, parameters, outsideCatalog, found).Check(ref readOnly);
        }

        return [.. found.Distinct()];
    }

    private static HashSet<string> Words(string words) => [.. words.Split(' ')];

    /// <summary>Split at semicolons. A command such as BEGIN also ends at its line, or begins one at depth 0.</summary>
    private static List<List<Token>> Statements(List<Token> tokens)
    {
        var (all, depth) = (new List<List<Token>> { new() }, 0);
        foreach (var token in tokens)
        {
            var current = all[^1];
            var command = current.Count > 0 && _commands.Contains(current[0].Up) && token.Line > current[0].Line;
            if (token.Is(";") || (current.Count > 0 && depth == 0 && (command || _commands.Contains(token.Up))))
            {
                (depth, current) = (0, []);
                all.Add(current);
            }

            depth +=
                token.Is("(") ? 1
                : token.Is(")") ? -1
                : 0;
            current.AddRange(token.Is(";") ? [] : [token]);
        }

        return [.. all.Where(statement => statement.Count > 0)];
    }

    private static List<Token> Tokens(string sql, List<string> found)
    {
        var tokens = new List<Token>();
        for (var at = 0; at < sql.Length; )
        {
            var match = Lexer().Match(sql, at);
            var (text, line) = (match.Value, 1 + sql.AsSpan(0, at).Count('\n'));
            var group = match.Groups.Cast<Group>().Skip(1).First(g => g.Success).Name;
            text = group == "o" ? Operator(text) : text;
            at += text.Length;
            Token? token = group switch
            {
                "space" or "comment" => null,
                "name" => new(Kind.Name, text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal), line),
                "text" when text[0] is 'E' or 'e' => new(Kind.Text, Escaped().Replace(Unquote(text[1..]), "$1"), line),
                "text" => new(Kind.Text, Unquote(text), line),
                "parameter" => new(Kind.Parameter, text, line),
                "number" => new(Kind.Number, text, line),
                "word" => new(Kind.Word, text, line),
                "o" => new(Kind.Operator, text, line),
                _ => new(Kind.Mark, text, line),
            };
            var open = text is "'" or "\"";
            found.AddRange(open ? [$"text: a quote that does not end (line {line})"] : []);
            tokens.AddRange(token is null || open ? [] : [token]);
        }

        return tokens;
    }

    /// <summary>As PostgreSQL reads it: a + or - at the end is the next token's, unless one of these is in it.</summary>
    private static string Operator(string op) =>
        op.Length > 1 && op[^1] is '+' or '-' && !op.Any("~!@#%^&|`?".Contains) ? Operator(op[..^1]) : op;

    private static string Unquote(string text) => text[1..^1].Replace("''", "'", StringComparison.Ordinal);

    [GeneratedRegex(
        """
        \G(?:(?<space>\s+)|(?<comment>--[^\n]*|/\*.*?\*/)|(?<name>"(?:[^"]|"")*")|(?<text>[Ee]'(?:[^'\\]|\\.|'')*'|'(?:[^']|'')*')|(?<parameter>\$\d+)|(?<number>(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)|(?<word>[A-Za-z_][A-Za-z0-9_$]*)|(?<cast>::)|(?<o>(?:(?!--|/\*)[-+*/<>=~!@#%^&|`?])+)|(?<mark>.))
        """,
        RegexOptions.Singleline
    )]
    private static partial Regex Lexer();

    [GeneratedRegex(@"\\(.)")]
    private static partial Regex Escaped();
}
