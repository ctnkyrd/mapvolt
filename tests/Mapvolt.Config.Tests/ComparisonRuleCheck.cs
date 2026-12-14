using System.Collections.Immutable;
using System.Globalization;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Checks what a comparison says about the rules of one style, on what the random document holds. The changes must
/// explain the whole difference: a rule that nobody names is the same in both documents, and a changed rule names every
/// key that differs once and no other. And the pairs are those of the matching, which leaves one answer. So a
/// change that is left out, named twice or given to a wrong rule fails here.
/// </summary>
internal static class ComparisonRuleCheck
{
    /// <summary>One key of a rule. Shown: null for a condition, whose text is checked by other tests.</summary>
    private sealed record Value(string Meaning, string? Shown);

    /// <summary>The first problem, or null.</summary>
    public static string? Problem(
        string rules,
        RandomStyle before,
        RandomStyle after,
        ImmutableArray<DocumentChange> all
    )
    {
        var old = before.Rules.Select(Keys).ToArray();
        var now = after.Rules.Select(Keys).ToArray();
        var (added, removed) = (new HashSet<int>(), new HashSet<int>());
        var pairs = new Dictionary<int, int>(); // new rule -> old rule
        var named = new Dictionary<int, List<DocumentChange>>();
        var orders = 0;
        foreach (var change in all)
        {
            if (change.Path == rules)
            {
                orders++;
                continue;
            }

            if (!change.Path.StartsWith(rules + "[", StringComparison.Ordinal))
            {
                continue;
            }

            var close = change.Path.IndexOf(']', rules.Length);
            var number = int.Parse(change.Path[(rules.Length + 1)..close], CultureInfo.InvariantCulture);
            if (change.Kind != ChangeKind.Changed)
            {
                var (set, count) = change.Kind == ChangeKind.Added ? (added, now.Length) : (removed, old.Length);
                if (
                    number >= count
                    || !set.Add(number)
                    || close != change.Path.Length - 1
                    || change.OldRule is not null
                )
                {
                    return $"{change} is not one whole rule, named once";
                }

                continue;
            }

            var was = change.OldRule ?? number;
            if (change.OldRule == number || number >= now.Length || was >= old.Length)
            {
                return $"{change} has a wrong number";
            }

            if (!pairs.TryAdd(number, was) && pairs[number] != was)
            {
                return $"new rule {number} is compared with two old rules";
            }

            if (!named.TryGetValue(number, out var list))
            {
                named[number] = list = [];
            }

            list.Add(change);
        }

        if (orders > 1 || pairs.Values.Distinct().Count() != pairs.Count)
        {
            return "the order or an old rule is named twice";
        }

        if (pairs.Keys.Any(added.Contains) || pairs.Values.Any(removed.Contains))
        {
            return "a rule is changed, and added or removed too";
        }

        // Every changed rule: exactly the keys that differ, each once, with both values.
        foreach (var (number, changes) in named)
        {
            var (a, b) = (old[pairs[number]], now[number]);
            var expected = a
                .Keys.Union(b.Keys)
                .Where(k => a.GetValueOrDefault(k)?.Meaning != b.GetValueOrDefault(k)?.Meaning);
            var keys = changes.Select(c => c.Path[(c.Path.IndexOf(']', rules.Length) + 2)..]).ToList();
            if (!expected.Order(StringComparer.Ordinal).SequenceEqual(keys.Order(StringComparer.Ordinal)))
            {
                return $"new rule {number} and old rule {pairs[number]} differ in {string.Join(", ", expected)}, named are {string.Join(", ", keys)}";
            }

            foreach (var (change, key) in changes.Zip(keys))
            {
                if (
                    change.Before == change.After
                    || !IsShown(change.Before, a.GetValueOrDefault(key))
                    || !IsShown(change.After, b.GetValueOrDefault(key))
                )
                {
                    return $"{change} has wrong values";
                }
            }
        }

        // The rules that nobody names are the same ones, in the same order if no line says otherwise.
        var oldRest = Enumerable
            .Range(0, old.Length)
            .Where(i => !removed.Contains(i) && !pairs.ContainsValue(i))
            .ToList();
        var newRest = Enumerable.Range(0, now.Length).Where(j => !added.Contains(j) && !pairs.ContainsKey(j)).ToList();
        var (oldTexts, newTexts) = (oldRest.ConvertAll(i => Text(old[i])), newRest.ConvertAll(j => Text(now[j])));
        if (
            orders == 0
                ? !oldTexts.SequenceEqual(newTexts)
                : !oldTexts.Order(StringComparer.Ordinal).SequenceEqual(newTexts.Order(StringComparer.Ordinal))
        )
        {
            return $"old rules {string.Join(", ", oldRest)} and new rules {string.Join(", ", newRest)} are not named, but they differ";
        }

        // The pairs are those of the matching, and so is what is left over.
        var partner = Partners(old, now);
        for (var j = 0; j < now.Length; j++)
        {
            var isEqual = partner[j] >= 0 && Text(old[partner[j]]) == Text(now[j]);
            var expected = isEqual || partner[j] < 0 ? -1 : partner[j];
            if (pairs.GetValueOrDefault(j, -1) != expected || added.Contains(j) != partner[j] < 0)
            {
                return $"new rule {j} belongs to {(partner[j] < 0 ? "no old rule" : $"old rule {partner[j]}")}, and the changes say something else";
            }
        }

        var places = partner.Where(i => i >= 0).ToList();
        var crossed = !places.SequenceEqual(places.Order());
        return crossed == (orders == 1)
            ? null
            : $"the matched rules {(crossed ? "cross" : "do not cross")}, but the line about the order is {(orders == 1 ? "" : "not ")}there";
    }

    /// <summary>
    /// The matching, step by step: equal rules at the start, equal rules at the end, equal rules between, then rules with the
    /// same condition and scale, then rules with the same look, each in order over the whole style. For each new rule its
    /// old one, or -1. Slow and simple: it looks at every old rule.
    /// </summary>
    private static int[] Partners(Dictionary<string, Value>[] old, Dictionary<string, Value>[] now)
    {
        var partner = Enumerable.Repeat(-1, now.Length).ToArray();
        for (var i = 0; i < Math.Min(old.Length, now.Length) && Text(old[i]) == Text(now[i]); i++)
        {
            partner[i] = i;
        }

        for (int i = old.Length - 1, j = now.Length - 1; i >= 0 && j >= 0; i--, j--)
        {
            if (partner[j] >= 0 || partner.Contains(i) || Text(old[i]) != Text(now[j]))
            {
                break;
            }

            partner[j] = i;
        }

        foreach (var same in new Func<Dictionary<string, Value>, string>[] { Text, ConditionOf, LookOf })
        {
            for (var j = 0; j < now.Length; j++)
            {
                if (partner[j] < 0)
                {
                    partner[j] = Array.FindIndex(old, o => same(o) == same(now[j]) && !IsTaken(o));
                }
            }
        }

        return partner;

        bool IsTaken(Dictionary<string, Value> rule) => partner.Contains(Array.IndexOf(old, rule));
    }

    /// <summary>
    /// True if there are as many rules as before, and each has the condition and the scale it had, which no other rule of
    /// the style has. Then every rule is compared with itself.
    /// </summary>
    public static bool KeepsItsConditions(RandomStyle before, RandomStyle after)
    {
        var old = before.Rules.ConvertAll(r => ConditionOf(Keys(r)));
        var now = after.Rules.ConvertAll(r => ConditionOf(Keys(r)));
        return old.SequenceEqual(now) && old.Distinct().Count() == old.Count;
    }

    private static bool IsShown(string? shown, Value? value)
    {
        static string Bare(string text) =>
            text.Replace("\"", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);

        return value is null ? shown == "(not set)"
            : value.Shown is null ? shown is not (null or "(not set)")
            : shown is not null && Bare(shown) == Bare(value.Shown);
    }

    private static string Text(Dictionary<string, Value> keys) =>
        string.Join("\n", keys.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key} {k.Value.Meaning}"));

    private static bool IsCondition(string key) =>
        key.StartsWith("when.", StringComparison.Ordinal) || key.StartsWith("scale.", StringComparison.Ordinal);

    private static string ConditionOf(Dictionary<string, Value> keys) =>
        Text(keys.Where(k => IsCondition(k.Key)).ToDictionary());

    /// <summary>Everything but the condition and the scale.</summary>
    private static string LookOf(Dictionary<string, Value> keys) =>
        Text(keys.Where(k => !IsCondition(k.Key)).ToDictionary());

    /// <summary>The keys of a rule with the defaults the reader fills in, by their path inside the rule.</summary>
    private static Dictionary<string, Value> Keys(Part rule)
    {
        var keys = new Dictionary<string, Value>();
        Collect(rule, "", keys);
        return keys;
    }

    private static void Collect(Part part, string prefix, Dictionary<string, Value> keys)
    {
        foreach (var key in part.Shape.Keys)
        {
            var written = part.Values.GetValueOrDefault(key.Name);
            if ((written ?? key.Default) is not { } value)
            {
                continue;
            }

            if (value.Columns is { } columns)
            {
                foreach (var (column, condition) in columns)
                {
                    keys.Add($"{prefix}{key.Name}.{column}", new Value(condition, null));
                }
            }
            else if (prefix != "scale." || value.Meaning != "0") // from 0 is the same as no "from"
            {
                keys.Add(prefix + key.Name, new Value(value.Meaning, value.Meaning));
            }
        }

        foreach (var (name, block) in part.Blocks)
        {
            Collect(block, $"{prefix}{name}.", keys);
        }
    }
}
