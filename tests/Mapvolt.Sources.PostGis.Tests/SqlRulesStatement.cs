using System.Globalization;

namespace Mapvolt.Sources.PostGis.Tests;

internal static partial class SqlRules
{
    private sealed class Statement(
        List<Token> t,
        string? ps,
        IReadOnlyDictionary<int, string> parameters,
        IReadOnlySet<string> outsideCatalog,
        List<string> found
    )
    {
        private readonly int[] _match = Matches(t);

        public void Check(ref bool readOnly)
        {
            var first = t[0].Up;
            var text = string.Join(' ', t.Select(token => token.Folded));
            if (first is "SET" or "RESET")
            {
                var exact = ps is not null && text == $"set local search_path = pg_catalog , {ps} , pg_temp";
                Expect(exact, 0, "SET: the only one is SET LOCAL search_path = pg_catalog, <PostGIS>, pg_temp");
                Expect(!exact || readOnly, 0, "SET: SET LOCAL needs a BEGIN READ ONLY before it");
            }
            else if (first is "BEGIN" or "COMMIT" or "ROLLBACK")
            {
                Expect(text is "begin read only" or "commit" or "rollback", 0, "transaction: write BEGIN READ ONLY");
                readOnly = first == "BEGIN";
            }
            else if (t.Where((x, i) => (x.Is("(") || x.Is(")") || x.Is("[") || x.Is("]")) && _match[i] < 0).Any())
            {
                Expect(false, 0, "text: the parentheses do not match");
            }
            else
            {
                var named = t.Where((x, i) => x.IsName && At(i + 1, "AS") && At(i + 2, "("));
                HashSet<string> ctes = [.. named.Select(x => x.Folded)];
                for (var i = 0; i < t.Count; i++)
                {
                    i = CheckToken(i, ctes);
                }

                CheckPrecedence();
            }
        }

        private int CheckToken(int i, HashSet<string> ctes)
        {
            var (x, prev) = (t[i], T(i - 1));
            if (x.Up == "OPERATOR" && At(i + 1, "("))
            {
                return CheckOperator(i);
            }

            var qualified = x.IsName && At(i + 1, ".") && T(i + 2).Kind is Kind.Word or Kind.Name;
            if (qualified && At(i + 3, "(") && !prev.Is("::"))
            {
                CheckCall(i, i + 2);
            }

            if (x.Is("::"))
            {
                CheckCast(i);
            }

            // An alias with its column list, as k(attnum, position) and AS w (name, value), or a CTE's columns.
            var call = x.IsName && !qualified && At(i + 1, "(") && !prev.Is(".") && !prev.Is("::");
            var cte = call && At(_match[i + 1] + 1, "AS") && At(_match[i + 1] + 2, "(");
            Expect(!call || cte || prev.Up is "AS" or "ORDINALITY", i, $"call: {x.Text} has no schema");
            var literal = x.Kind == Kind.Word && x.IsName && T(i + 1).Kind == Kind.Text && !prev.Is(".");
            Expect(!literal, i, $"type: the literal of type {x.Text} has no schema");
            var hidden = x.Up switch
            {
                "LIKE" or "ILIKE" or "BETWEEN" or "SIMILAR" or "NULLIF" or "USING" or "NATURAL" or "IN" => x.Up,
                "DISTINCT" when prev.Up == "IS" || (prev.Up == "NOT" && T(i - 2).Up == "IS") => "IS DISTINCT FROM",
                "CASE" when T(i + 1).Up != "WHEN" => "CASE x WHEN",
                _ => null,
            };
            Expect(hidden is null, i, $"hidden operator: {hidden} compares with an operator of the search path");
            var from = x.Up is "FROM" or "JOIN" && prev.Up != "DISTINCT" ? (T(i + 1).Up == "ONLY" ? i + 2 : i + 1) : -1;
            var bare = from > 0 && T(from).IsName && !At(from + 1, ".") && !At(from + 1, "(");
            Expect(!bare || ctes.Contains(T(from).Folded), from, $"relation: {T(from).Text} has no schema");
            Expect(!_commands.Contains(x.Up), i, "transaction: a command inside a statement");
            var negative = x.Is("-") && IsPrefix(i);
            var star = x.Is("*") && (prev.Is("(") || prev.Is(".") || prev.Is(",") || prev.Up == "SELECT");
            var op = x.Kind == Kind.Operator && !star && !negative;
            Expect(!op, i, $"operator: {x.Text} is not written OPERATOR(schema.{x.Text})");
            var number = T(i + 1).Kind == Kind.Number;
            Expect(!negative || !number, i, "negative number: write it quoted, as '-1'::pg_catalog.float8");
            Expect(!negative || number, i, "hidden operator: unary minus");
            return i;
        }

        private void CheckCall(int schemaAt, int nameAt)
        {
            var (schema, name, open) = (t[schemaAt].Folded, t[nameAt].Folded, nameAt + 1);
            var arguments = Split(open + 1, _match[open] - 1);
            if (schema == "pg_catalog")
            {
                Expect(!_postGis.ContainsKey(name), nameAt, $"PostGIS: {name} is called in pg_catalog");
                Expect(name != "set_config", nameAt, "SET: set_config changes a setting");
                var format = name == "format" && arguments.Count == 2 && arguments[0].From == arguments[0].To;
                if (format && t[arguments[0].From] is { Kind: Kind.Text, Text: "%s" })
                {
                    // The form that makes text with the output function and keeps NULL.
                    var value = t[arguments[1].From..(arguments[1].To + 1)].Select(Show);
                    string[] guard = ["CASE", "WHEN", .. value, "IS", "NULL", "THEN", "NULL", "ELSE"];
                    var start = schemaAt - guard.Length;
                    var guarded = start >= 0 && t[start..schemaAt].Select(Show).SequenceEqual(guard);
                    var message = "text form: format needs CASE WHEN x IS NULL THEN NULL ELSE ... END";
                    Expect(guarded && At(_match[open] + 1, "END"), schemaAt, message);
                }

                return;
            }

            if (schema != ps || !_postGis.TryGetValue(name, out var signature))
            {
                var message =
                    schema == ps ? $"PostGIS: {name} is not on the allow-list" : $"call: {schema} is not known";
                Expect(false, nameAt, message);
                return;
            }

            var (expected, count) = (signature.Arguments, arguments.Count);
            Expect(count == expected.Length, nameAt, $"PostGIS: {name} takes {expected.Length} arguments, not {count}");
            for (var k = 0; k < Math.Min(count, expected.Length); k++)
            {
                var (type, problem) = TypeOf(arguments[k].From, arguments[k].To);
                var fits = type == expected[k] || type == "?" || (type == "case" && expected[k] == "geometry");
                var message = $"PostGIS: argument {k + 1} of {name} is {problem ?? type}, not {expected[k]}";
                Expect(fits, arguments[k].From, message);
            }

            for (var j = open + 1; j < _match[open]; j++)
            {
                Expect(!IsColumn(j) || At(j + 1, "::"), j, $"PostGIS: column {t[j].Text} in {name} has no cast");
            }
        }

        private int CheckOperator(int i)
        {
            var close = _match[i + 1];
            var (schema, op) = (T(i + 2).Folded, string.Concat(t[Math.Min(i + 4, close)..close].Select(x => x.Text)));
            var qualified = close - i >= 5 && t[i + 2].IsName && t[i + 3].Is(".");
            var postGis = qualified && schema == ps;
            Expect(qualified, i, "operator: OPERATOR(...) has no schema");
            Expect(!qualified || postGis || schema == "pg_catalog", i, $"operator: schema {schema} is not known");
            var minus = qualified && schema == "pg_catalog" && op == "-" && IsPrefix(i);
            Expect(!minus, i, "hidden operator: unary minus");
            Expect(!postGis || _postGisOperators.Contains(op), i, $"PostGIS: operator {op} is not on the allow-list");
            Expect(!postGis || IsGeometryBefore(i - 1), i, $"PostGIS: the left side of {op} is not geometry");
            Expect(!postGis || IsGeometryAfter(close + 1), i, $"PostGIS: the right side of {op} is not geometry");
            return close;
        }

        private void CheckCast(int i)
        {
            var (schema, name, _) = TypeAt(i + 1);
            Expect(schema is not null, i, $"type: {name} has no schema");
            Expect(schema is null or "pg_catalog" || schema == ps, i, $"type: schema {schema} is not known");
            var column = i > 0 && IsColumn(i - 1) ? t[i - 1].Folded : "";
            var cast = name == "text" && outsideCatalog.Contains(column);
            Expect(!cast, i, $"text cast: the type of {column} is not in pg_catalog. Use pg_catalog.format('%s', ...)");
        }

        /// <summary>All OPERATOR forms share one precedence, so an operand that is one goes in parentheses.</summary>
        private void CheckPrecedence()
        {
            var (outer, seen) = (new Stack<bool>(), false);
            for (var i = 0; i < t.Count; i++)
            {
                var form = t[i].Up == "OPERATOR" && At(i + 1, "(");
                var infix = form && !IsPrefix(i);
                Expect(!infix || !seen, i, "precedence: an operand that is an OPERATOR form needs parentheses");
                if (form)
                {
                    (seen, i) = (seen || infix, _match[i + 1]);
                }
                else if (t[i].Is("(") || t[i].Is("["))
                {
                    outer.Push(seen);
                    seen = false;
                }
                else
                {
                    var close = (t[i].Is(")") || t[i].Is("]")) && outer.Count > 0;
                    seen = close ? outer.Pop() : seen && !t[i].Is(",") && !_bindLess.Contains(t[i].Up);
                }
            }
        }

        /// <summary>The type of an argument, or "?" for a parameter of unknown type, or a problem.</summary>
        private (string? Type, string? Problem) TypeOf(int from, int to)
        {
            for (; from < to && t[from].Is("(") && _match[from] == to; from++, to--) { }

            var cast = -1;
            for (var j = from; j <= to; j = After(j))
            {
                cast = t[j].Is("::") ? j : cast;
            }

            var (first, single) = (t[from], from == to);
            var (schema, name, _) = TypeAt(cast + 1);
            var exact = _postGisTypes.Contains(name.TrimEnd('[', ']')) ? schema == ps : schema == "pg_catalog";
            var call = first.IsName && At(from + 1, ".") && At(from + 3, "(") && _match[from + 3] == to;
            var array = first.Up == "ARRAY" && At(from + 1, "[") && _match[from + 1] == to;
            var parts = array ? Split(from + 2, to - 1).Select(part => TypeOf(part.From, part.To).Type) : [];
            var parameter = single && first.Kind == Kind.Parameter;
            var key = parameter ? int.Parse(first.Text[1..], CultureInfo.InvariantCulture) : 0;
            var integer = single && first.Kind == Kind.Number && first.Text.All(char.IsAsciiDigit);
            var returns = call && first.Folded == ps ? _postGis.GetValueOrDefault(T(from + 2).Folded).Returns : null;
            return 0 switch
            {
                _ when cast >= 0 => exact ? (name, null) : (null, $"of type {schema}.{name}"),
                _ when parameter => (parameters.GetValueOrDefault(key, "?"), null),
                _ when integer && first.Text.Length < 10 => ("int4", null),
                _ when single && first.Up is "TRUE" or "FALSE" => ("bool", null),
                _ when single => (null, first.IsName ? "a bare column" : $"the untyped literal {Show(first)}"),
                _ when returns is not null => (returns, null),
                _ when call => (null, "a call of another type"),
                _ when array && parts.All(type => type is "geometry" or "case") => ("geometry[]", null),
                _ when first.Up == "CASE" && t[to].Up == "END" => ("case", null),
                _ => (null, "an expression of no exact type"),
            };
        }

        /// <summary>schema.name or name, with [] for an array. The schema is null when the text has none.</summary>
        private (string? Schema, string Name, int End) TypeAt(int k)
        {
            var qualified = At(k + 1, ".");
            var (schema, end) = (qualified ? T(k).Folded : null, qualified ? k + 2 : k);
            var name = T(end).Folded;
            for (; At(end + 1, "[") && At(end + 2, "]"); end += 2, name += "[]") { }

            return (schema, name, end);
        }

        private bool IsGeometryBefore(int k) =>
            (T(k).Folded == "geometry" && At(k - 1, ".") && T(k - 2).Folded == ps && At(k - 3, "::"))
            || (At(k, ")") && _match[k] >= 3 && TypeOf(_match[k] - 3, k).Type == "geometry");

        private bool IsGeometryAfter(int k) =>
            T(k).IsName && At(k + 1, ".") && At(k + 3, "(")
                ? TypeOf(k, _match[k + 3]).Type == "geometry"
                : At(k + 1, "::") && TypeOf(k, TypeAt(k + 2).End).Type == "geometry";

        /// <summary>A name that stands for a column, not for a schema, a function, a type or an alias list.</summary>
        private bool IsColumn(int j) =>
            t[j].IsName
            && !At(j + 1, ".")
            && !At(j + 1, "(")
            && !At(j - 1, "::")
            && !(At(j - 1, ".") && At(j - 3, "::"));

        private bool IsPrefix(int i)
        {
            var before = T(i - 1);
            var operand = before.Up is "END" or "NULL" or "TRUE" or "FALSE" or "CURRENT_USER";
            var form = before.Is(")") && _match[i - 1] > 0 && t[_match[i - 1] - 1].Up == "OPERATOR";
            var mark = before.Is("(") || before.Is("[") || before.Is(",");
            var keyword = _keywords.Contains(before.Up) && !operand;
            return i == 0 || mark || form || keyword || before.Kind == Kind.Operator;
        }

        private List<(int From, int To)> Split(int from, int to)
        {
            var parts = new List<(int, int)>();
            for (var j = from; j <= to; j++)
            {
                var start = j;
                for (; j <= to && !t[j].Is(","); j = After(j)) { }
                parts.Add((start, j - 1));
            }

            return parts;
        }

        private static int[] Matches(List<Token> t)
        {
            var (match, open) = (Enumerable.Repeat(-1, t.Count).ToArray(), new Stack<int>());
            for (var i = 0; i < t.Count; i++)
            {
                if (t[i].Is("(") || t[i].Is("["))
                {
                    open.Push(i);
                }
                else if ((t[i].Is(")") || t[i].Is("]")) && open.TryPop(out var o))
                {
                    (match[o], match[i]) = (i, o);
                }
            }

            return match;
        }

        /// <summary>The next token, or the one after the closing parenthesis.</summary>
        private int After(int j) => _match[j] > j ? _match[j] + 1 : j + 1;

        private bool At(int k, string text) => T(k).Is(text);

        private Token T(int k) => k >= 0 && k < t.Count ? t[k] : new(Kind.Mark, "", 0);

        private void Expect(bool holds, int i, string message)
        {
            var near = string.Join(' ', t[Math.Clamp(i - 3, 0, t.Count)..Math.Clamp(i + 4, 0, t.Count)].Select(Show));
            found.AddRange(holds ? [] : [$"{message} (line {T(i).Line}: {near})"]);
        }

        private static string Show(Token x) =>
            x.Kind == Kind.Name ? $"\"{x.Text}\""
            : x.Kind == Kind.Text ? $"'{x.Text}'"
            : x.Text;
    }
}
