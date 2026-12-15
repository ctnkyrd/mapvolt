using System.Runtime.InteropServices;

namespace Mapvolt.Host;

/// <summary>A key that is valid, by its hash.</summary>
/// <param name="ExpiresEnd">UTC ticks of the first moment when it is not valid, or the largest value.</param>
internal readonly record struct KeyEntry(string Client, long ExpiresEnd);

/// <summary>
/// What the lines of one read say at one moment: which keys are valid, and how many are revoked, expired and damaged.
/// Never changed after it is made, so lookups on other threads need no lock.
/// </summary>
internal sealed class KeyJudgement
{
    private const int MostLinesNamed = 10;

    private KeyJudgement(Dictionary<string, KeyEntry> valid, Dictionary<string, string> known)
    {
        Valid = valid;
        Lookup = valid.GetAlternateLookup<ReadOnlySpan<char>>();
        Known = known.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>Hash in lower case hexadecimal to its client.</summary>
    public Dictionary<string, KeyEntry> Valid { get; }

    /// <summary>The same, found by a span of characters: a lookup then allocates nothing.</summary>
    public Dictionary<string, KeyEntry>.AlternateLookup<ReadOnlySpan<char>> Lookup { get; }

    /// <summary>
    /// Hash to client for every key that has one client in the lines, valid or not: a revoked key sent in the address
    /// is still a key that leaked.
    /// </summary>
    public Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> Known { get; }

    public int Revoked { get; private set; }

    public int Expired { get; private set; }

    /// <summary>Keys of good lines that wait, because a line is damaged and the key was not valid before.</summary>
    public int Waiting { get; private set; }

    /// <summary>Numbers of the damaged lines, also those of a hash with two clients.</summary>
    public int[] Damaged { get; private set; } = [];

    /// <summary>UTC ticks of the first end of a valid key: from then on this judgement is out of date.</summary>
    public long NextChange { get; private set; } = long.MaxValue;

    /// <summary>For example <c>3 valid (planning 2, portal 1), 1 revoked, 1 expired, 0 damaged</c>.</summary>
    public string Summary
    {
        get
        {
            var clients = Valid
                .Values.GroupBy(e => e.Client, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key} {g.Count()}");
            var of = Valid.Count == 0 ? "" : $" ({string.Join(", ", clients)})";
            return $"{Valid.Count} valid{of}, {Revoked} revoked, {Expired} expired, {Damaged.Length} damaged";
        }
    }

    /// <summary>The numbers of the damaged lines, the first few.</summary>
    public string DamagedNumbers =>
        string.Join(", ", Damaged.Take(MostLinesNamed))
        + (Damaged.Length > MostLinesNamed ? $" and {Damaged.Length - MostLinesNamed} more" : "");

    /// <summary>
    /// The rules of the lines. A key is invalid if one of its lines is revoked or expired, if it is remembered as
    /// revoked, if two lines give it two clients, or if a damaged line names it. If a line is damaged, a key is valid
    /// only if <paramref name="before"/>, the last judgement from lines, had it for the same client.
    /// </summary>
    /// <param name="now">UTC ticks.</param>
    /// <param name="remembered">Hashes that were revoked in two equal reads.</param>
    /// <param name="before">Null at the start: the lines then apply as they are.</param>
    public static KeyJudgement Of(KeyLines lines, long now, HashSet<string> remembered, KeyJudgement? before)
    {
        var groups = new Dictionary<string, Group>(lines.Good.Length, StringComparer.Ordinal);
        foreach (var line in lines.Good)
        {
            ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, line.Hash, out var exists);
            group = exists
                ? new Group(
                    group.Client,
                    group.IsMixed || group.Client != line.Client,
                    group.IsRevoked || line.IsRevoked,
                    Math.Min(group.End, line.ExpiresEnd)
                )
                : new Group(line.Client, false, line.IsRevoked, line.ExpiresEnd);
        }
        List<int> damaged = [.. lines.Damaged, .. lines.Good.Where(l => groups[l.Hash].IsMixed).Select(l => l.Number)];
        damaged.Sort();

        var valid = new Dictionary<string, KeyEntry>(StringComparer.Ordinal);
        var known = groups
            .Where(g => !g.Value.IsMixed)
            .ToDictionary(g => g.Key, g => g.Value.Client, StringComparer.Ordinal);
        var named = lines.Named.GetAlternateLookup<ReadOnlySpan<char>>();
        var result = new KeyJudgement(valid, known) { Damaged = [.. damaged] };
        foreach (var (hash, group) in groups)
        {
            if (group.IsRevoked || remembered.Contains(hash))
            {
                result.Revoked++;
            }
            else if (group.End <= now)
            {
                result.Expired++;
            }
            else if (group.IsMixed || named.Contains(hash.AsSpan(0, KeyLines.PrefixLength)))
            {
                continue;
            }
            else if (damaged.Count > 0 && before is not null && !IsValidFor(before, hash, group.Client, now))
            {
                result.Waiting++;
            }
            else
            {
                valid.Add(hash, new KeyEntry(group.Client, group.End));
                result.NextChange = Math.Min(result.NextChange, group.End);
            }
        }
        return result;
    }

    /// <summary>Valid at this moment: a key that has expired since the judgement is not valid before.</summary>
    private static bool IsValidFor(KeyJudgement judgement, string hash, string client, long now) =>
        judgement.Valid.TryGetValue(hash, out var entry) && entry.Client == client && now < entry.ExpiresEnd;

    private readonly record struct Group(string Client, bool IsMixed, bool IsRevoked, long End);
}
