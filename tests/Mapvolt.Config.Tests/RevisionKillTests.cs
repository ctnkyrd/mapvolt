using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Mapvolt.Config.Tests;

/// <summary>
/// A process that stores and activates without a pause
/// is killed at 100 random moments. The old or the new revision is active, never a mix. To repeat a run, set
/// MAPVOLT_KILL_SEED to the seed that it printed; the moments are then the same, what they hit may differ.
/// </summary>
public sealed class RevisionKillTests(ITestOutputHelper output)
{
    private const int Kills = 100;
    private const int FewestInside = 30;
    private const int LatestMicroseconds = 60_000;

    [Fact]
    [Trait("Revisions", "7")]
    public async Task After_a_kill_at_a_random_moment_the_old_or_the_new_revision_is_active()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no signals.");
        }

        var seed = int.TryParse(
            Environment.GetEnvironmentVariable("MAPVOLT_KILL_SEED"),
            CultureInfo.InvariantCulture,
            out var given
        )
            ? given
            : Random.Shared.Next();
        output.WriteLine($"seed {seed}");
        var random = new Random(seed);
        var clock = Stopwatch.StartNew();
        using var folder = new RevisionFolder();
        using var other = new RevisionFolder();
        var seen = new Seen();

        // One revision from here, in the form the worker uses. In an empty folder the first reads take long, because
        // ReadActive tries again, and no kill would come later than that. RevisionStateTests has the first store.
        using (var writer = RevisionFolder.Writer(folder.Open()))
        {
            var first = RevisionFolder.Document("# after 0\nversion: 1\n# end\n");
            var stored = RevisionFolder.Stored(writer.Store(first, folder.Open().ReadActive(), null));
            RevisionFolder.Activated(writer.Activate(stored.Number));
            seen.Take([$"stored {stored.Number}", $"active {stored.Number}"], "the first revision");
        }

        for (var kill = 1; kill <= Kills; kill++)
        {
            using var worker = RevisionWorker.Start(
                "loop",
                folder.Path,
                [random.Next().ToString(CultureInfo.InvariantCulture), other.Path]
            );
            Assert.Equal("ready", await worker.NextLineAsync());
            var moment = TimeSpan.FromMicroseconds(random.Next(LatestMicroseconds));
            for (var since = Stopwatch.StartNew(); since.Elapsed < moment; )
            {
                Thread.SpinWait(20);
            }

            worker.Kill();

            var context = $"kill {kill} after {moment.TotalMilliseconds} ms, seed {seed}";
            var lines = await worker.RestAsync();
            Assert.True(
                worker.ExitCode == 128 + 9,
                $"{context}: the worker ended by itself. {await worker.ErrorsAsync()}"
            );
            seen.Take(lines, context);
            CheckActive(folder, seen, context);
        }

        CheckHistory(folder, seen, $"at the end, seed {seed}");
        output.WriteLine(
            $"{Kills} kills in {clock.Elapsed.TotalSeconds:F1} s: {seen.InStore} in a store, {seen.InActivate} in an "
                + $"activate. {seen.Stored.Count} revisions were stored, {seen.Active.Count} were active."
        );
        Assert.True(
            seen.InStore + seen.InActivate >= FewestInside,
            $"Only {seen.InStore + seen.InActivate} of {Kills} kills hit an operation, seed {seed}. The test proves nothing."
        );
    }

    /// <summary>The active revision is the last one that was confirmed, or the one that was being activated.</summary>
    private static void CheckActive(RevisionFolder folder, Seen seen, string context)
    {
        var active = folder.Open().ReadActive();
        var confirmed = seen.Active[^1];
        Assert.False(active.IsDamaged, context);
        Assert.True(
            active.Number is not null && (active.Number == confirmed || active.Number == seen.Activating),
            $"{context}: {active.Number} is active, but {confirmed} was confirmed and {seen.Activating} was on its way."
        );
        var facts = CheckRevision(folder, active.Number.Value, context);
        if (facts.Number != confirmed)
        {
            Assert.Equal(confirmed, facts.Parent);
            seen.Active.Add(facts.Number);
        }
    }

    /// <summary>Everything that was ever confirmed is still there, and the chain of parents is what was active.</summary>
    private static void CheckHistory(RevisionFolder folder, Seen seen, string context)
    {
        var chain = new List<long>();
        for (var next = folder.Open().ReadActive().Number; next is { } number; )
        {
            chain.Add(number);
            Assert.True(chain.Count <= seen.Active.Count, $"{context}: the chain is longer than the history.");
            next = CheckRevision(folder, number, context).Parent;
        }

        chain.Reverse();
        Assert.Equal(seen.Active, chain);

        var list = folder.Open().List();
        Assert.All(list, entry => Assert.Null(entry.Error));
        Assert.All(list, entry => CheckRevision(folder, entry.Number, context));
        Assert.Empty(seen.Stored.Except(list.Select(entry => entry.Number)));
        Assert.Equal(seen.Active, list.Where(entry => entry.WasActive == true).Select(entry => entry.Number).Reverse());
        Assert.DoesNotContain(list, entry => entry.WasActive is null);
    }

    /// <summary>The worker writes the parent into the first line of the text, and a mark into the last.</summary>
    private static RevisionFacts CheckRevision(RevisionFolder folder, long number, string context)
    {
        var result = folder.Open().Read(number);
        Assert.True(result.Revision is not null, $"{context}: {number} cannot be read. {result.Error}");
        var (facts, text) = result.Revision;
        Assert.Equal(number, facts.Number);
        Assert.Equal(RevisionFolder.Hash(Encoding.UTF8.GetBytes(text)), facts.Sha256);
        Assert.StartsWith($"# after {facts.Parent ?? 0}\n", text, StringComparison.Ordinal);
        Assert.EndsWith("# end\n", text, StringComparison.Ordinal);
        return facts;
    }

    /// <summary>What the workers said, over all rounds.</summary>
    private sealed class Seen
    {
        public List<long> Stored { get; } = [];

        public List<long> Active { get; } = [];

        /// <summary>The revision that was being activated when the last kill came.</summary>
        public long? Activating { get; private set; }

        public int InStore { get; private set; }

        public int InActivate { get; private set; }

        public void Take(string[] lines, string context)
        {
            Activating = null;
            foreach (var line in lines)
            {
                var words = line.Split(' ');
                var number = words.Length > 1 ? long.Parse(words[1], CultureInfo.InvariantCulture) : 0;
                switch (words[0])
                {
                    case "stored":
                        Assert.True(
                            Stored.Count == 0 || number > Stored[^1],
                            $"{context}: the number {number} was given after {(Stored.Count == 0 ? 0 : Stored[^1])}."
                        );
                        Stored.Add(number);
                        break;
                    case "activate":
                        Activating = number;
                        break;
                    case "active":
                        Active.Add(number);
                        Activating = null;
                        break;
                }
            }

            var last = lines.Length == 0 ? "" : lines[^1];
            InStore += last == "store" ? 1 : 0;
            InActivate += last.StartsWith("activate ", StringComparison.Ordinal) ? 1 : 0;
        }
    }
}
