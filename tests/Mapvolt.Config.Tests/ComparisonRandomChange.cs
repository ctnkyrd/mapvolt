namespace Mapvolt.Config.Tests;

/// <summary>One change that was made to a random document, and how the comparison has to name it.</summary>
/// <param name="Pattern">The key or the structure that changed, for example "layers.*.title". Counted by the test.</param>
/// <param name="Path">Where, as in an error message.</param>
internal sealed record RandomChange(string Pattern, string Path, Func<DocumentChange, bool> Names, bool MayBeSeveral)
{
    /// <summary>How the value may be shown, before and after. Null inside: only "(not set)". Null: it is not checked.</summary>
    public (string[]? Before, string[]? After)? Values { get; init; }

    /// <summary>For a condition: the path of every column that differs. Each has to be named once. Null: not checked.</summary>
    public string[]? Columns { get; init; }
}

/// <summary>Changes a copy of a random document in places that do not touch each other.</summary>
internal sealed class RandomChanges(Random random, RandomDocument document)
{
    private readonly List<string> _taken = [];

    public List<RandomChange> Made { get; } = [];

    /// <summary>The structures of a document. Together with the keys they are everything the digest depends on.</summary>
    public static readonly string[] Structures =
    [
        "layers: added",
        "layers: removed",
        "layers: order",
        "sources: added",
        "sources: removed",
        "styles: added",
        "styles: removed",
        "styles: order without default",
        "rules: added",
        "rules: removed",
        "rules: order",
    ];

    /// <summary>Tries once. Sometimes the chosen change does not fit the document; then nothing happens.</summary>
    public void Try()
    {
        if (random.Next(3) == 0)
        {
            Structure(Structures[random.Next(Structures.Length)]);
            return;
        }

        // First the kind of key, then one of its places: a key that occurs once is chosen as often as a colour.
        var kinds = Places().GroupBy(p => p.Pattern).ToArray();
        var places = kinds[random.Next(kinds.Length)].ToArray();
        places[random.Next(places.Length)].Change();
    }

    /// <summary>
    /// Rules move, come, go and change at the same time, in every style. No change is recorded: only
    /// <see cref="ComparisonRuleCheck"/> can say whether the comparison explains the result.
    /// </summary>
    public void MixRules()
    {
        foreach (var style in document.Layers.SelectMany(l => l.Styles))
        {
            for (var steps = random.Next(1, 6); steps > 0; steps--)
            {
                var at = random.Next(style.Rules.Count);
                var rule = style.Rules[at];
                switch (random.Next(5))
                {
                    case 0:
                        style.Rules.RemoveAt(at);
                        style.Rules.Insert(random.Next(style.Rules.Count + 1), rule);
                        break;
                    case 1 when style.Rules.Count > 1:
                        style.Rules.RemoveAt(at);
                        break;
                    case 2:
                        style.Rules.Insert(at, document.CreateRule(random));
                        break;
                    case 3: // the same rule twice
                        style.Rules.Insert(random.Next(style.Rules.Count + 1), rule.Copy());
                        break;
                    default:
                        var other = document.CreateRule(random);
                        var key = new[] { "when", "fill" }[random.Next(2)];
                        if (other.Values.TryGetValue(key, out var value))
                        {
                            rule.Values[key] = value;
                        }
                        else
                        {
                            rule.Values.Remove(key); // only "when" can be missing
                        }

                        break;
                }
            }
        }
    }

    private bool Take(string path)
    {
        static bool Inside(string inner, string outer) =>
            inner.StartsWith(outer, StringComparison.Ordinal)
            && (inner.Length == outer.Length || inner[outer.Length] is '.' or '[');

        if (_taken.Any(t => Inside(t, path) || Inside(path, t)))
        {
            return false;
        }

        _taken.Add(path);
        return true;
    }

    // ---- keys ----

    private IEnumerable<(string Pattern, Action Change)> Places()
    {
        var parts = new List<(string Path, Part Part, string? Name)>
        {
            ("server", document.Server, null),
            ("wfs", document.Wfs, null),
            ("limits", document.Limits, null),
        };
        parts.AddRange(document.Sources.Select(s => ($"sources.{s.Name}", s.Head, (string?)null)));
        foreach (var layer in document.Layers)
        {
            parts.Add(($"layers.{layer.Name}", layer.Head, layer.Name));
            foreach (var style in layer.Styles)
            {
                var path = $"layers.{layer.Name}.styles.{style.Name}";
                parts.Add((path, style.Head, null));
                parts.AddRange(style.Rules.Select((r, i) => ($"{path}.rules[{i}]", r, (string?)null)));
            }
        }

        return parts.SelectMany(p => PlacesOf(p.Path, p.Part, p.Name));
    }

    private IEnumerable<(string Pattern, Action Change)> PlacesOf(string path, Part part, string? layer)
    {
        foreach (var key in part.Shape.Keys)
        {
            yield return ($"{part.Shape.Pattern}.{key.Name}", () => ChangeValue(path, part, key, layer));
        }

        foreach (var (name, shape) in part.Shape.Blocks)
        {
            yield return (shape.Pattern, () => ChangeBlock(path, part, name, shape));
            if (part.Blocks.TryGetValue(name, out var block))
            {
                foreach (var place in PlacesOf($"{path}.{name}", block, null))
                {
                    yield return place;
                }
            }
        }
    }

    private void ChangeValue(string parentPath, Part part, Key key, string? layer)
    {
        var path = $"{parentPath}.{key.Name}";
        var isScale = part.Shape.Pattern.EndsWith(".scale", StringComparison.Ordinal);
        var fallback = layer is not null && key.Name == "title" ? new Literal($"\"{layer}\"") : key.Default;
        var before = part.Values.GetValueOrDefault(key.Name) ?? fallback;
        var mayGo = !key.Required && !(isScale && part.Values.Count == 1) && !IsLastPaint(part, key.Name);
        Literal? written = mayGo && random.Next(3) == 0 ? null : key.Make(random, document);
        var after = written ?? fallback;
        // Both ends of a scale are one subject: the comparison may name "scale" as a whole.
        if (after?.Meaning == before?.Meaning || !Take(isScale ? parentPath : path))
        {
            return;
        }

        if (written is null)
        {
            part.Values.Remove(key.Name);
        }
        else
        {
            part.Values[key.Name] = written;
        }

        var isCondition = key.Name is "when" or "filter";
        Made.Add(
            new RandomChange(
                $"{part.Shape.Pattern}.{key.Name}",
                path,
                c =>
                    c.Path == path
                    || (isScale && c.Path == parentPath)
                    || (key.Name == "overview" && c.Path == path + ".finest")
                    || (isCondition && c.Path.StartsWith(path + ".", StringComparison.Ordinal)),
                MayBeSeveral: isCondition
            )
            {
                // The shape of a condition is open, and that of "scale" and "overview" when they are named as a whole.
                Values =
                    isCondition || isScale || key.Name == "overview"
                        ? null
                        : (Shown(key, before, fallback), Shown(key, after, fallback)),
                Columns = isCondition ? Differing(path, before?.Columns, after?.Columns) : null,
            }
        );
        if (isCondition)
        {
            Conditions.Add((key.Name, before?.Meaning + after?.Meaning));
        }
    }

    private static string[] Differing(
        string path,
        IReadOnlyDictionary<string, string>? before,
        IReadOnlyDictionary<string, string>? after
    )
    {
        var (old, now) = (before ?? new Dictionary<string, string>(), after ?? new Dictionary<string, string>());
        return
        [
            .. old
                .Keys.Union(now.Keys)
                .Where(c => old.GetValueOrDefault(c) != now.GetValueOrDefault(c))
                .Select(c => $"{path}.{c}")
                .Order(StringComparer.Ordinal),
        ];
    }

    /// <summary>
    /// The first spelling. Three things may be written in more than one way: one column as "id" or "[id]", bytes with or without "B",
    /// and a default, which the comparison cannot tell from a key that is not there.
    /// </summary>
    private static string[]? Shown(Key key, Literal? value, Literal? fallback)
    {
        if (value is null)
        {
            return null;
        }

        var isBytes = key.Name == "waiting_bytes" && value.Meaning.All(char.IsAsciiDigit);
        string[] shown = key.Name == "key" || isBytes ? value.Spellings : [value.Meaning];
        return value.Meaning == fallback?.Meaning ? [.. shown, "(not set)"] : shown;
    }

    /// <summary>The conditions that changed, old and new text together, to count the operators.</summary>
    public List<(string Key, string Text)> Conditions { get; } = [];

    /// <summary>A rule and a symbol that draw nothing are refused, so the last of these keys has to stay.</summary>
    private static bool IsLastPaint(Part part, string name)
    {
        string[] paints = ["fill", "stroke", "symbol"];
        return paints.Contains(name)
            && part.Shape.Keys.Any(k => k.Name == "fill")
            && paints.Count(p => part.Values.ContainsKey(p) || part.Blocks.ContainsKey(p)) == 1;
    }

    private void ChangeBlock(string parentPath, Part part, string name, Shape shape)
    {
        var path = $"{parentPath}.{name}";
        var isThere = part.Blocks.ContainsKey(name);
        if ((isThere && IsLastPaint(part, name)) || !Take(path))
        {
            return;
        }

        if (isThere)
        {
            part.Blocks.Remove(name);
        }
        else
        {
            part.Blocks[name] = document.Fill(random, shape);
        }

        Made.Add(new RandomChange(shape.Pattern, path, IsAtOrBelow(path), MayBeSeveral: true));
    }

    private static Func<DocumentChange, bool> IsAtOrBelow(string path) =>
        c => c.Path == path || c.Path.StartsWith(path + ".", StringComparison.Ordinal);

    // ---- structures ----

    private void Structure(string what)
    {
        var layer = document.Layers.Count == 0 ? null : document.Layers[random.Next(document.Layers.Count)];
        var style = layer is null || layer.Styles.Count == 0 ? null : layer.Styles[random.Next(layer.Styles.Count)];
        switch (what)
        {
            case "layers: added":
            {
                var name = $"new_{document.Layers.Count}_{random.Next(1000)}";
                if (Take($"layers.{name}"))
                {
                    document.Layers.Insert(random.Next(document.Layers.Count + 1), document.CreateLayer(random, name));
                    Add(what, $"layers.{name}", ChangeKind.Added);
                }

                break;
            }
            case "layers: removed" when layer is not null && Take($"layers.{layer.Name}"):
                document.Layers.Remove(layer);
                Add(what, $"layers.{layer.Name}", ChangeKind.Removed);
                break;
            case "layers: order" when document.Layers.Count > 1 && Take("order"):
            {
                // Only layers that stay: their order is compared at the end, because others may come and go.
                var at = random.Next(document.Layers.Count);
                var moved = document.Layers[at];
                document.Layers.RemoveAt(at);
                document.Layers.Insert(
                    (at + random.Next(1, document.Layers.Count + 1)) % (document.Layers.Count + 1),
                    moved
                );
                break;
            }
            case "sources: added":
            {
                var name = $"new_{document.Sources.Count}_{random.Next(1000)}";
                if (Take($"sources.{name}"))
                {
                    document.Sources.Add((name, document.CreateSource(random)));
                    Add(what, $"sources.{name}", ChangeKind.Added);
                }

                break;
            }
            case "sources: removed":
            {
                var free = document
                    .Sources.Where(s => document.Layers.All(l => l.Head.Values["source"].Meaning != s.Name))
                    .ToArray();
                if (free.Length > 0 && document.Sources.Count > 1 && Take($"sources.{free[0].Name}"))
                {
                    document.Sources.Remove(free[0]);
                    Add(what, $"sources.{free[0].Name}", ChangeKind.Removed);
                }

                break;
            }
            case "styles: added" when layer is not null:
            {
                var name = layer.Styles.All(s => s.Name != "default") && random.Next(2) == 0 ? "default" : "added";
                if (layer.Styles.All(s => s.Name != name) && Take($"layers.{layer.Name}.styles.{name}"))
                {
                    layer.Styles.Insert(random.Next(layer.Styles.Count + 1), document.CreateStyle(random, name));
                    Add(what, $"layers.{layer.Name}.styles.{name}", ChangeKind.Added);
                }

                break;
            }
            case "styles: removed" when style is not null && Take($"layers.{layer!.Name}.styles.{style.Name}"):
                layer.Styles.Remove(style);
                Add(what, $"layers.{layer.Name}.styles.{style.Name}", ChangeKind.Removed);
                break;
            case "styles: order without default"
                when layer is { FirstStyleCounts: not null, Styles.Count: > 1 } && Take($"layers.{layer.Name}.styles"):
            {
                var path = $"layers.{layer.Name}.styles";
                layer.Styles.Reverse();
                Made.Add(
                    new RandomChange(
                        what,
                        path,
                        c => c.Path.StartsWith(path, StringComparison.Ordinal),
                        MayBeSeveral: false
                    )
                );
                break;
            }
            case "rules: added" when style is not null && Take(RulesOf(layer!, style)):
            {
                var at = random.Next(style.Rules.Count + 1);
                style.Rules.Insert(at, document.CreateRule(random));
                Add(what, $"{RulesOf(layer!, style)}[{at}]", ChangeKind.Added);
                break;
            }
            case "rules: removed" when style is { Rules.Count: > 1 } && Take(RulesOf(layer!, style)):
            {
                var at = random.Next(style.Rules.Count);
                style.Rules.RemoveAt(at);
                Add(what, $"{RulesOf(layer!, style)}[{at}]", ChangeKind.Removed);
                break;
            }
            case "rules: order" when style is { Rules.Count: > 1 } && Take(RulesOf(layer!, style)):
            {
                var path = RulesOf(layer!, style);
                var first = style.Rules[0];
                style.Rules.RemoveAt(0);
                style.Rules.Insert(random.Next(1, style.Rules.Count + 1), first);
                Made.Add(new RandomChange(what, path, c => c.Path == path, MayBeSeveral: false));
                break;
            }
        }
    }

    private static string RulesOf(RandomLayer layer, RandomStyle style) =>
        $"layers.{layer.Name}.styles.{style.Name}.rules";

    private void Add(string what, string path, ChangeKind kind) =>
        Made.Add(new RandomChange(what, path, c => c.Path == path && c.Kind == kind, MayBeSeveral: false));
}
