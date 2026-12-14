using System.Collections.Immutable;

namespace Mapvolt.Config;

/// <summary>Styles of a layer and the rules of a style.</summary>
internal static class ComparisonRules
{
    /// <summary>
    /// Styles are matched by name, one by one: its keys, then its rules; removed styles come last. The style that answers
    /// an empty STYLES= is the one called "default", or else the first. If that is another style now, for any reason, it
    /// is a line of its own: the path is "layers.x.styles".
    /// </summary>
    public static void Styles(Changes changes, string layer, LayerModel x, LayerModel y)
    {
        static string Default(ImmutableArray<StyleModel> styles) =>
            (styles.FirstOrDefault(s => s.Name == "default") ?? styles.FirstOrDefault())?.Name ?? "default"; // no styles: the generated one

        var old = x.Styles.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var now = y.Styles.ToDictionary(s => s.Name, StringComparer.Ordinal);
        if (Default(x.Styles) != Default(y.Styles))
        {
            string Shown(string name) => Show.Quote(name);
            changes.Add(ChangeKind.Changed, layer + ".styles", Shown(Default(x.Styles)), Shown(Default(y.Styles)));
        }

        foreach (var style in y.Styles)
        {
            var path = $"{layer}.styles.{style.Name}";
            if (old.TryGetValue(style.Name, out var was))
            {
                changes.Part(path + ".", Flat.Style(was), Flat.Style(style));
                new RuleMatch(changes, path + ".rules", was.Rules, style.Rules).Run();
            }
            else
            {
                changes.Add(ChangeKind.Added, path, null, Show.Count(style.Rules.Length, "rule", "rules"));
            }
        }

        foreach (var style in x.Styles.Where(s => !now.ContainsKey(s.Name)))
        {
            changes.Add(ChangeKind.Removed, $"{layer}.styles.{style.Name}");
        }
    }

    /// <summary>
    /// Rules have no name. They are matched in this order: equal rules at the start, equal rules at the end, equal rules
    /// in order; then rules with the same condition and scale, in order (also if there is none); then rules with the same
    /// look (all but condition and scale), in order. What is left is added or removed. No likeness, no scores. Pairs that
    /// cross are one more line, "order changed". Every step is one pass with a dictionary, so the work is linear.
    /// </summary>
    private sealed class RuleMatch(
        Changes changes,
        string rules,
        ImmutableArray<RuleModel> a,
        ImmutableArray<RuleModel> b
    )
    {
        private readonly string[] _keysA = [.. a.Select(Canonical.Rule)];
        private readonly string[] _keysB = [.. b.Select(Canonical.Rule)];
        private readonly int[] _partner = [.. Enumerable.Repeat(-1, b.Length)];
        private readonly bool[] _taken = new bool[a.Length];
        private readonly Flat?[] _flatA = new Flat?[a.Length];
        private readonly Flat?[] _flatB = new Flat?[b.Length];

        private Flat FlatA(int i) => _flatA[i] ??= Flat.Rule(a[i]);

        private Flat FlatB(int j) => _flatB[j] ??= Flat.Rule(b[j]);

        private void Match(int i, int j) => (_partner[j], _taken[i]) = (i, true);

        public void Run()
        {
            if (_keysA.AsSpan().SequenceEqual(_keysB))
            {
                return;
            }

            var (start, endA, endB) = (0, a.Length, b.Length);
            for (; start < Math.Min(endA, endB) && _keysA[start] == _keysB[start]; start++)
            {
                Match(start, start);
            }

            while (endA > start && endB > start && _keysA[endA - 1] == _keysB[endB - 1])
            {
                Match(--endA, --endB);
            }

            Pair(i => _keysA[i], j => _keysB[j]);
            Pair(i => Part(FlatA(i), condition: true), j => Part(FlatB(j), condition: true));
            Pair(i => Part(FlatA(i), condition: false), j => Part(FlatB(j), condition: false));
            if (_partner.Where(p => p >= 0).ToList() is var p && p.Zip(p.Skip(1)).Any(pair => pair.Second < pair.First))
            {
                changes.Add(ChangeKind.Changed, rules);
            }

            for (var j = 0; j < b.Length; j++)
            {
                if (_partner[j] < 0)
                {
                    changes.Add(ChangeKind.Added, $"{rules}[{j}]", null, Summary(FlatB(j)));
                }
                else if (_keysA[_partner[j]] != _keysB[j])
                {
                    var (was, moved) = (_partner[j], _partner[j] == j ? (int?)null : _partner[j]);
                    var first = changes.Count;
                    changes.Part($"{rules}[{j}].", FlatA(was), FlatB(j), moved);
                    changes.Guard(first, $"{rules}[{j}]", moved);
                }
            }

            foreach (var i in Enumerable.Range(0, a.Length).Where(i => !_taken[i]))
            {
                changes.Add(ChangeKind.Removed, $"{rules}[{i}]", Summary(FlatA(i)));
            }
        }

        /// <summary>Pairs the rules that have no partner yet and the same key, in order.</summary>
        private void Pair(Func<int, string> keyA, Func<int, string> keyB)
        {
            if (!_partner.Contains(-1) || !_taken.Contains(false))
            {
                return;
            }

            var free = Enumerable
                .Range(0, a.Length)
                .Where(i => !_taken[i])
                .GroupBy(keyA, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Queue<int>(g), StringComparer.Ordinal);
            foreach (var j in Enumerable.Range(0, b.Length).Where(j => _partner[j] < 0))
            {
                if (free.TryGetValue(keyB(j), out var queue) && queue.TryDequeue(out var i))
                {
                    Match(i, j);
                }
            }
        }

        /// <summary>The condition and the scale of a rule (the keys that say which features it is for), or all the others.</summary>
        private static string Part(Flat flat, bool condition) =>
            string.Join(
                '\n',
                flat.Keys.Where(k =>
                        (
                            k.Path.StartsWith("when.", StringComparison.Ordinal)
                            || k.Path.StartsWith("scale.", StringComparison.Ordinal)
                        ) == condition
                    )
                    .Select(k => $"{k.Path} {k.Value}")
            );

        /// <summary>All keys of a rule that are set, for a rule that is new or gone.</summary>
        private static string Summary(Flat flat) => string.Join(", ", flat.Keys.Select(k => $"{k.Path} {k.Value}"));
    }
}
