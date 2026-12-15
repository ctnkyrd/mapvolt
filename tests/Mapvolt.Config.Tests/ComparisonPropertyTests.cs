using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Mapvolt.Config.Tests;

/// <summary>
/// What must hold for the comparison of any two documents, on random ones. The seed is fixed, so a failure can be
/// repeated; MAPVOLT_COMPARISON_SEED sets another one. Every failure prints the seed, the number of the pair and
/// both documents.
/// </summary>
[Trait("Package", "Comparison")]
public sealed partial class ComparisonPropertyTests(ITestOutputHelper output)
{
    private const int Pairs = 3000;

    private static readonly int Seed = int.TryParse(
        Environment.GetEnvironmentVariable("MAPVOLT_COMPARISON_SEED"),
        NumberStyles.None,
        CultureInfo.InvariantCulture,
        out var seed
    )
        ? seed
        : 20261214;

    private sealed record Pair(ConfigurationDocument Before, ConfigurationDocument After, string Context)
    {
        public ImmutableArray<DocumentChange> Compare()
        {
            try
            {
                return DocumentComparison.Compare(Before, After);
            }
            catch (Exception ex) when (ex is not NotImplementedException)
            {
                Assert.Fail($"{ex.GetType().Name} from Compare. {Context}\n{ex}");
                return [];
            }
        }
    }

    /// <summary>The message is made only when it is needed: it holds two documents.</summary>
    private static void Check(bool condition, Func<string> problem)
    {
        if (!condition)
        {
            Assert.Fail(problem());
        }
    }

    private static Pair Parse(int number, string before, string after)
    {
        var context = $"Seed {Seed}, pair {number}.\n--- before ---\n{before}\n--- after ---\n{after}";
        var (a, b) = (ConfigurationDocument.Parse(before), ConfigurationDocument.Parse(after));
        Assert.True(a.IsValid && b.IsValid, $"{string.Join("\n", a.Errors.Concat(b.Errors))}\n{context}");
        return new Pair(a.Document, b.Document, context);
    }

    // ---- the digest decides ----

    [Fact]
    public void No_change_if_and_only_if_the_digests_are_equal()
    {
        var random = new Random(Seed);
        var (same, different) = (0, 0);
        for (var number = 0; number < Pairs; number++)
        {
            var document = RandomDocument.Create(random);
            var other = document.Copy();
            switch (number % 3)
            {
                case 0: // the same content, written differently
                    break;
                case 1: // one attempt to change it, which may do nothing
                    new RandomChanges(random, other).Try();
                    break;
                default: // another document, which shares names with the first
                    other = RandomDocument.Create(random);
                    break;
            }

            var pair = Parse(number, document.Write(random), other.Write(random));
            var changes = pair.Compare();
            var equal = pair.Before.Digest == pair.After.Digest;
            Assert.True(number % 3 != 0 || equal, $"the generator changed the content. {pair.Context}");
            Check(changes.IsEmpty == equal, () =>
                $"digests {(equal ? "equal" : "different")}, but {changes.Length} changes. {Show(changes)}\n{pair.Context}"
            );
            CheckShape(pair, document, other, changes);
            CheckRules(pair, document, other, changes);
            CheckText(random, pair, changes);
            _ = equal ? same++ : different++;
        }

        output.WriteLine($"Seed {Seed}: {Pairs} pairs, {same} with equal digests, {different} with different ones.");
        Assert.True(same >= Pairs / 3 && different >= Pairs / 3, $"{same} equal, {different} different pairs");
    }

    /// <summary>Rules that move and change at the same time, so that only the order of the matching says what belongs together.</summary>
    [Fact]
    public void Whatever_happens_to_the_rules_of_a_style_the_changes_explain_it()
    {
        var random = new Random(Seed + 2);
        var (orders, crossed) = (0, 0);
        for (var number = 0; number < Pairs; number++)
        {
            var document = RandomDocument.Create(random);
            var other = document.Copy();
            new RandomChanges(random, other).MixRules();
            var pair = Parse(number, document.Write(random), other.Write(random));
            var changes = pair.Compare();

            CheckShape(pair, document, other, changes);
            CheckRules(pair, document, other, changes);
            CheckText(random, pair, changes);
            orders += changes.Count(c => c.Path.EndsWith(".rules", StringComparison.Ordinal));
            crossed += changes.Count(c => c.OldRule is not null);
        }

        output.WriteLine(
            $"Seed {Seed}: {orders} styles in another order, {crossed} keys of rules with another number."
        );
        Assert.True(orders >= 500 && crossed >= 500, $"{orders} orders, {crossed} keys of moved rules");
    }

    /// <summary>
    /// The check above must be able to fail: a change that is left out, named twice, or given to another rule or with
    /// another value is noticed in every style whose changes were right.
    /// </summary>
    [Fact]
    public void The_check_of_the_rules_notices_every_change_that_is_missing_doubled_or_wrong()
    {
        var random = new Random(Seed + 3);
        var tried = 0;
        for (var number = 0; number < Pairs / 10; number++)
        {
            var document = RandomDocument.Create(random);
            var other = document.Copy();
            new RandomChanges(random, other).MixRules();
            var pair = Parse(number, document.Write(random), other.Write(random));
            var changes = pair.Compare();
            foreach (
                var (rules, was, now) in from l in other.Layers
                from s in l.Styles
                select (
                    $"layers.{l.Name}.styles.{s.Name}.rules",
                    document.Layers.Single(o => o.Name == l.Name).Styles.Single(o => o.Name == s.Name),
                    s
                )
            )
            {
                if (ComparisonRuleCheck.Problem(rules, was, now, changes) is not null)
                {
                    continue; // the other tests report it
                }

                foreach (var change in changes.Where(c => IsBelow(c.Path, [rules])))
                {
                    tried++;
                    void Notices(string what, ImmutableArray<DocumentChange> wrong) =>
                        Check(ComparisonRuleCheck.Problem(rules, was, now, wrong) is not null, () =>
                            $"{what} is not noticed: {change}. {Show(changes)}\n{pair.Context}"
                        );

                    Notices("left out", changes.Remove(change));
                    Notices("named twice", changes.Add(change));
                    if (change.Kind == ChangeKind.Changed && change.Path != rules)
                    {
                        Notices("another old value", changes.Replace(change, change with { Before = change.After }));
                        var old = change.OldRule
                            ?? int.Parse(change.Path[(rules.Length + 1)..change.Path.IndexOf(']')]);
                        Notices("another old rule", changes.Replace(change, change with { OldRule = old + 1 }));
                    }
                }
            }
        }

        Assert.True(tried >= 500, $"only {tried} changes were tried");
    }

    /// <summary>The rules of every style that both documents have, and which style is used by default.</summary>
    private static void CheckRules(
        Pair pair,
        RandomDocument before,
        RandomDocument after,
        ImmutableArray<DocumentChange> changes
    )
    {
        foreach (var layer in after.Layers)
        {
            var path = $"layers.{layer.Name}.styles";
            var lines = changes.Where(c => c.Path == path).Select(c => (c.Kind, c.Before, c.After)).ToArray();
            var old = before.Layers.SingleOrDefault(l => l.Name == layer.Name);
            (ChangeKind, string?, string?)[] expected =
                old is null || old.StyleByDefault == layer.StyleByDefault
                    ? []
                    : [(ChangeKind.Changed, $"\"{old.StyleByDefault}\"", $"\"{layer.StyleByDefault}\"")];
            Check(lines.SequenceEqual(expected), () =>
                $"{path}: expected for the style by default: {string.Join(", ", expected)}. {Show(changes)}\n{pair.Context}"
            );

            foreach (var style in layer.Styles)
            {
                if (old?.Styles.SingleOrDefault(s => s.Name == style.Name) is { } was)
                {
                    var rules = $"{path}.{style.Name}.rules";
                    var problem = ComparisonRuleCheck.Problem(rules, was, style, changes);
                    Check(problem is null, () => $"{rules}: {problem}. {Show(changes)}\n{pair.Context}");
                }
            }
        }
    }

    /// <summary>What holds for any pair: subject and path fit, nothing is named twice, the order is server, sources, layers.</summary>
    private static void CheckShape(
        Pair pair,
        RandomDocument before,
        RandomDocument after,
        ImmutableArray<DocumentChange> changes
    )
    {
        string Problem(string what) => $"{what}. {Show(changes)}\n{pair.Context}";

        var old = before.Layers.Select(l => l.Name).ToList();
        var now = after.Layers.Select(l => l.Name).ToList();
        var previous = 0;
        foreach (var change in changes)
        {
            var parts = change.Path.Split('.');
            var subject = parts[0] switch
            {
                "server" or "wfs" or "limits" => "server",
                "sources" when parts.Length > 1 => $"source {parts[1]}",
                "layers" when parts.Length > 1 => parts[1],
                "layers" => "layers", // the order of the layers
                _ => "",
            };
            Check(subject == change.Subject, () => Problem($"{change} has the wrong subject"));
            Check(change.Kind != ChangeKind.Added || IsNotSet(change.Before), () =>
                Problem($"{change} is added and has a value before")
            );
            Check(change.Kind != ChangeKind.Removed || IsNotSet(change.After), () =>
                Problem($"{change} is removed and has a value after")
            );
            var place =
                parts[0] == "sources" ? 1
                : parts[0] != "layers" ? 0
                : parts.Length == 1 ? 2
                : now.Contains(parts[1]) ? 3 + now.IndexOf(parts[1])
                : 1000 + old.IndexOf(parts[1]);
            Check(place >= previous, () => Problem($"{change} is in the wrong place"));
            previous = place;
        }

        Check(changes.Select(c => (c.Kind, c.Path)).Distinct().Count() == changes.Length, () =>
            Problem("a place is named twice")
        );

        var both = now.Where(old.Contains).ToList();
        if (both.SequenceEqual(old.Where(now.Contains)))
        {
            var unchanged = both.Count(n =>
                !changes.Any(c =>
                    c.Path == $"layers.{n}" || c.Path.StartsWith($"layers.{n}.", StringComparison.Ordinal)
                )
            );
            Check(DocumentComparison.UnchangedLayers(pair.Before, pair.After) == unchanged, () =>
                Problem(
                    $"{DocumentComparison.UnchangedLayers(pair.Before, pair.After)} unchanged layers, not {unchanged}"
                )
            );
        }
    }

    private static void CheckText(Random random, Pair pair, ImmutableArray<DocumentChange> changes)
    {
        var unchanged = DocumentComparison.UnchangedLayers(pair.Before, pair.After);
        string text;
        string whole;
        var limit = random.Next(1, 30);
        try
        {
            whole = DocumentComparison.Describe(changes, unchanged, int.MaxValue);
            text = DocumentComparison.Describe(changes, unchanged, limit);
        }
        catch (Exception ex) when (ex is not NotImplementedException)
        {
            Assert.Fail($"{ex.GetType().Name} from Describe. {pair.Context}\n{ex}");
            return;
        }

        string Context() => $"limit {limit}\n{text}\n{pair.Context}";
        Check(!whole.Contains(RandomDocument.Mark, StringComparison.Ordinal), () => $"a comment is shown: {Context()}");
        Check(changes.IsEmpty == whole.StartsWith("No change.", StringComparison.Ordinal), Context);
        if (changes.IsEmpty)
        {
            return;
        }

        // One line for each change, with its sign and its subject.
        var lines = ComparisonDocs.Statements(whole);
        Check(lines.Select(l => (l.Sign, l.Subject)).SequenceEqual(changes.Select(Head)), () =>
            $"not one line for each change with its sign and subject: {whole}\n{Show(changes)}\n{Context()}"
        );

        var left = changes.Length - limit;
        var names = changes
            .Skip(limit)
            .Where(c => Head(c).Sign == '-' && c.Path.StartsWith("layers.", StringComparison.Ordinal))
            .Select(c => c.Subject)
            .ToList();
        var gone = names.Count;
        var five = string.Join(", ", names.Take(5)) + (gone > 5 ? ", ..." : "");
        var more =
            left <= 0
                ? null
                : $"  ... and {left} more {(left == 1 ? "line" : "lines")}"
                    + (gone == 0 ? "." : $" ({gone} removed {(gone == 1 ? "layer" : "layers")} among them: {five}).");
        Check(ComparisonDocs.More(text) == more, () => $"expected: {more}\n{Context()}");
        // Compared without the column, which may depend on the subjects that are shown.
        Check(lines.Take(limit).SequenceEqual(ComparisonDocs.Statements(text)), () => $"{whole}\n{Context()}");
        var last = unchanged == 1 ? "  1 layer unchanged." : $"  {unchanged} layers unchanged.";
        Check(text.TrimEnd('\n').EndsWith("\n\n" + last, StringComparison.Ordinal), Context);
    }

    private static (char Sign, string Subject) Head(DocumentChange change)
    {
        var parts = change.Path.Split('.');
        var isWhole = parts is ["layers" or "sources", _];
        var sign =
            isWhole && change.Kind == ChangeKind.Added ? '+'
            : isWhole && change.Kind == ChangeKind.Removed ? '-'
            : '~';
        var isLayerWithAnotherMeaning = parts is ["layers", "server" or "source" or "layers", ..];
        return (sign, isLayerWithAnotherMeaning ? $"layer {change.Subject}" : change.Subject);
    }

    // ---- every changed key is named by exactly one change ----

    [Fact]
    public void Every_changed_key_is_named_by_exactly_one_change_and_nothing_else_is_named()
    {
        var random = new Random(Seed + 1);
        var count = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var (exact, free) = (0, 0);
        void Count(string pattern) => count[pattern] = count.GetValueOrDefault(pattern) + 1;

        for (var number = 0; number < Pairs; number++)
        {
            var document = RandomDocument.Create(random);
            var other = document.Copy();
            var changer = new RandomChanges(random, other);
            for (var attempts = random.Next(1, 9); attempts > 0; attempts--)
            {
                changer.Try();
            }

            var pair = Parse(number, document.Write(random), other.Write(random));
            CheckRules(pair, document, other, pair.Compare());
            var open = RulesThatMayHaveOtherPartners(document, other, changer.Made);
            if (CheckNames(pair, document, other, changer.Made, open))
            {
                Count("layers: order");
            }

            var inRules = changer.Made.Where(m => m.Path.Contains(".rules[", StringComparison.Ordinal)).ToList();
            free += inRules.Count(m => IsBelow(m.Path, open));
            exact += inRules.Count(m => !IsBelow(m.Path, open));

            changer.Made.ForEach(m => Count(m.Pattern));
            foreach (var (key, text) in changer.Conditions)
            {
                foreach (Match match in Operator().Matches(text))
                {
                    Count($"{key}.{match.Groups[1].Value}");
                }
            }
        }

        output.WriteLine($"Seed {Seed}: {Pairs} pairs. How often each key or structure changed:");
        output.WriteLine(
            $"Changes in rules: {exact} at the place of the change, {free} where the pairs may be others."
        );
        Assert.True(exact >= 500 && free >= 100, $"{exact} at their place, {free} elsewhere");
        output.WriteLine(string.Join("\n", count.Select(c => $"{c.Value, 6}  {c.Key}")));
        var expected = KeysOfTheDocument().Concat(RandomChanges.Structures).ToList();
        Assert.True(expected.Count > 60, $"only {expected.Count} keys were found in the document");
        var missing = expected.Where(k => !count.ContainsKey(k)).ToList();
        Assert.True(
            missing.Count == 0,
            $"Seed {Seed}: these keys of the document never changed, so this test says nothing about them: {string.Join(", ", missing)}. Add them to {nameof(RandomDocument)}."
        );
    }

    /// <summary>
    /// The styles in which a key of a rule changed so that the matching may pair the rules in another way than
    /// the test changed them: if the condition and the look of a rule both changed, it is one removed and one added rule,
    /// and a rule with another condition may now be the partner of its neighbour. There
    /// <see cref="ComparisonRuleCheck"/> alone decides. In every other style each changed key has to be named at its
    /// place. A whole rule that was added, removed or moved always has one answer, because all the others stay equal.
    /// </summary>
    private static string[] RulesThatMayHaveOtherPartners(
        RandomDocument before,
        RandomDocument after,
        IReadOnlyList<RandomChange> made
    ) =>
        [
            .. from layer in after.Layers
            from style in layer.Styles
            let rules = $"layers.{layer.Name}.styles.{style.Name}.rules"
            where
                made.Any(m =>
                    m.Path.StartsWith(rules + "[", StringComparison.Ordinal)
                    && !m.Pattern.StartsWith("rules:", StringComparison.Ordinal)
                )
            let old = before.Layers.Single(l => l.Name == layer.Name).Styles.Single(s => s.Name == style.Name)
            where !ComparisonRuleCheck.KeepsItsConditions(old, style)
            select rules,
        ];

    private static bool IsBelow(string path, string[] rules) =>
        rules.Any(r => path == r || path.StartsWith(r + "[", StringComparison.Ordinal));

    /// <summary>True if the order of the layers that stay changed.</summary>
    private static bool CheckNames(
        Pair pair,
        RandomDocument before,
        RandomDocument after,
        IReadOnlyList<RandomChange> made,
        string[] open
    )
    {
        var changes = pair.Compare();
        string Problem(string what) =>
            $"{what}\nMade: {string.Join(", ", made.Select(m => $"{m.Pattern} at {m.Path}"))}\n{Show(changes)}\n{pair.Context}";

        var rest = changes.Where(c => !IsBelow(c.Path, open)).ToList();
        foreach (var change in made.Where(m => !IsBelow(m.Path, open)))
        {
            var named = rest.Where(change.Names).ToList();
            Check(change.MayBeSeveral ? named.Count >= 1 : named.Count == 1, () =>
                Problem($"{change.Path} is named by {named.Count} changes")
            );
            if (change.Values is { } values)
            {
                Check(IsShown(named[0].Before, values.Before) && IsShown(named[0].After, values.After), () =>
                    Problem(
                        $"{named[0]} should say {values.Before?[0] ?? "(not set)"} -> {values.After?[0] ?? "(not set)"}"
                    )
                );
            }

            Check(
                change.Columns is not { } columns
                    || named.Select(c => c.Path).Order(StringComparer.Ordinal).SequenceEqual(columns),
                () => Problem($"{change.Path}: every column that differs must be named once")
            );
            Check(named.All(c => c.Kind != ChangeKind.Changed || IsOrder(c.Path) || c.Before != c.After), () =>
                Problem($"{change.Path}: both values look the same")
            );
            rest.RemoveAll(named.Contains);
        }

        // The style by default is checked by CheckRules: once if it is another one, otherwise never.
        rest.RemoveAll(c =>
            c.Path.StartsWith("layers.", StringComparison.Ordinal) && c.Path.Split('.') is [_, _, "styles"]
        );

        // Another connection of a source counts the layers that read it; nothing else has a count.
        foreach (var change in changes)
        {
            var readers = change.Path.EndsWith(".connection", StringComparison.Ordinal)
                ? after.Layers.Count(l => $"source {l.Head.Values["source"].Meaning}" == change.Subject)
                : 0;
            Check(change.Layers == (readers == 0 ? null : readers), () =>
                Problem($"{change} should count {readers} layers")
            );
        }

        var names = after.Layers.Select(l => l.Name).ToList();
        var stayed = before.Layers.Select(l => l.Name).Where(names.Contains).ToList();
        var orderChanged = !stayed.SequenceEqual(names.Where(stayed.Contains));
        Check(rest.Count == (orderChanged ? 1 : 0), () =>
            Problem(
                $"{(orderChanged ? "one change for the order of the layers" : "nothing else")} expected, but also named: {string.Join(", ", rest)}"
            )
        );
        return orderChanged;
    }

    private static bool IsOrder(string path) => path.EndsWith(".rules", StringComparison.Ordinal);

    private static bool IsNotSet(string? value) => value is null or "(not set)";

    /// <summary>One of the ways to show it, apart from quotes and spaces. An empty list may also be "not set".</summary>
    private static bool IsShown(string? value, string[]? shown)
    {
        static string Bare(string text) => Ignored().Replace(text, "");

        return IsNotSet(value)
            ? shown is null || shown.Contains("(not set)") || shown.Contains("[]")
            : shown is not null && shown.Any(s => Bare(s) == Bare(value!));
    }

    private static string Show(ImmutableArray<DocumentChange> changes) => "Changes:\n" + string.Join("\n", changes);

    // ---- which keys does a document have? ----

    /// <summary>
    /// Asks the reader of the document, not a list in this test: an unknown key makes it name the keys it allows. So a
    /// key that is added to the document later makes the property test fail until the test changes it too.
    /// </summary>
    private static IEnumerable<string> KeysOfTheDocument()
    {
        const string source = "sources: { s: { type: postgis, connection: \"env:A\" } }";
        static string Layer(string body) => $"{source}\nlayers: {{ a: {{ source: s, table: t, {body} }} }}";
        static string Rule(string body) => Layer($"styles: {{ x: {{ rules: [{{ {body} }}] }} }}");
        const string rule = "layers.*.styles.*.rules[*]";

        (string Pattern, string Text)[] sections =
        [
            ("", "?: 1"),
            ("server", "server: { ?: 1 }"),
            ("wfs", "wfs: { ?: 1 }"),
            ("limits", "limits: { ?: 1 }"),
            ("sources.*", "sources: { s: { type: postgis, connection: \"env:A\", ?: 1 } }"),
            ("layers.*", Layer("?: 1")),
            ("layers.*.overview", Layer("overview: { ?: 1 }")),
            ("filter", Layer("filter: { c: { ?: 1 } }")),
            ("layers.*.styles.*", Layer("styles: { x: { ?: 1 } }")),
            (rule, Rule("?: 1")),
            ("when", Rule("fill: \"#ffffff\", when: { c: { ?: 1 } }")),
            (rule + ".scale", Rule("scale: { ?: 1 }")),
            (rule + ".stroke", Rule("stroke: { ?: 1 }")),
            (rule + ".stroke.casing", Rule("stroke: { casing: { ?: 1 } }")),
            (rule + ".symbol", Rule("symbol: { ?: 1 }")),
            (rule + ".symbol.stroke", Rule("symbol: { stroke: { ?: 1 } }")),
        ];
        // These hold other keys, or have one possible value, or are counted among the structures.
        string[] without =
        [
            "version",
            "server",
            "wfs",
            "limits",
            "sources",
            "layers",
            "sources.*.type",
            "layers.*.styles",
            "layers.*.overview.finest", // counted as layers.*.overview
            "layers.*.styles.*.rules",
            "clients", // names, compared in AccessDocumentTests
            "layers.*.access", // names, compared in AccessDocumentTests and LayerAccessTests
        ];
        return sections
            .SelectMany(s => AllowedKeys(s.Text).Select(k => s.Pattern.Length == 0 ? k : $"{s.Pattern}.{k}"))
            .Except(without);
    }

    private static string[] AllowedKeys(string text)
    {
        const string unknown = "zzzzqqqqzzzz";
        var errors = ConfigurationDocument
            .Parse("version: 1\n" + text.Replace("?", unknown, StringComparison.Ordinal))
            .Errors;
        var error = Assert.Single(errors, e =>
            e.Message.Contains($"unknown key \"{unknown}\"", StringComparison.Ordinal)
        );
        var match = Allowed().Match(error.Message);
        Assert.True(match.Success, $"the error does not list the keys: {error.Message}");
        return match.Groups[1].Value.Split(", ");
    }

    [GeneratedRegex(@"Allowed keys: ([a-z_, ]+)\.")]
    private static partial Regex Allowed();

    [GeneratedRegex(@"\b(eq|ne|gte|gt|lte|lt): ")]
    private static partial Regex Operator();

    [GeneratedRegex("[\"' ]")]
    private static partial Regex Ignored();
}
