using Mapvolt.Core;
using static Mapvolt.Host.Tests.LoopRig;

namespace Mapvolt.Host.Tests;

/// <summary>The loop against a small model of its contract, with random answers for each table and round.</summary>
public sealed class LoopModelTests
{
    private const string Misfit = "It does not fit its table any more; the operator has to check it.";
    private static readonly string[] _layers = ["lakes", "parks", "roads"];
    private static readonly string[] _answers = ["fits", "misses", "misses", "dropped", "busy", "busy", "throws"];

    [Fact]
    public async Task Every_round_does_what_the_model_says()
    {
        for (var seed = 0; seed < 300; seed++)
        {
            await RunAsync(new Random(seed), $"seed {seed}");
        }
    }

    private static async Task RunAsync(Random random, string run)
    {
        var rig = new LoopRig(Fits);
        // The model: what is off, with its reason and box, and the level of each line of the log.
        var off = _layers.ToDictionary(l => l, _ => (Reason: "", Box: (Box?)null));
        var (log, known, failure) = ("", new Dictionary<string, string>(), ""); // known: what the log said of a misfit
        for (var (round, isReady) = (0, false); round < 10; round++)
        {
            var says = off.Keys.ToDictionary(l => l, _ => _answers[random.Next(_answers.Length)]);
            // A misfit ends the first round, so that is seldom.
            says = isReady || random.Next(5) == 0 ? says : off.Keys.ToDictionary(l => l, _ => "busy");
            var (box, error) = (new Box(random.Next(1000), 0, 2000, 100), $"error {random.Next(2)}");
            rig.Answer = async layer =>
                says[layer.Name] switch // a layer that nobody should ask for is not in this list
                {
                    "fits" => await Fits(layer),
                    "misses" => await MissesColumn(layer) with { Extent = box },
                    "dropped" => await Dropped(layer),
                    "busy" => await Fails(ErrorKind.Busy),
                    _ => throw new InvalidOperationException(error),
                };

            var before = rig.State.Current;
            await (round == 0 ? rig.StartAsync() : Task.Run(() => rig.Clock.Advance(rig.Clock.Waits.Single())));

            if (says.ContainsValue("throws"))
            {
                await rig.RestAsync();
                log += error == failure ? "" : "error ";
                failure = error;
                AssertSame((5.0, log), (rig.Clock.Waits.Single().TotalSeconds, LogOf(rig)));
                Assert.Same(before, rig.State.Current);
                continue;
            }

            string[] misfits = [.. says.Where(s => s.Value is "misses" or "dropped").Select(s => s.Key)];
            (string Reason, Box? Box) Off(string l) =>
                says[l] == "busy"
                    ? (
                        $"Its table in source {(l == "parks" ? "land" : "city")} cannot be read at the moment.",
                        off[l].Box
                    )
                    : (Misfit, off[l].Box ?? (says[l] == "misses" ? box : null));
            var now = says.Keys.Where(l => says[l] != "fits").ToDictionary(l => l, Off);
            string[] news = [.. misfits.Where(l => known.GetValueOrDefault(l) != says[l])];
            var silent = says.Where(s => s.Value == "busy").Select(s => s.Key == "parks" ? "land" : "city").Distinct();
            log += string.Concat((isReady ? news : silent).Select(_ => "warn "));
            log +=
                !isReady && misfits.Length > 0 ? "crit "
                : !isReady || now.Count < off.Count ? "info "
                : "";
            known = known.Where(k => says[k.Key] == "busy").ToDictionary();
            misfits.ToList().ForEach(l => known[l] = says[l]);
            failure = "";

            if (now.Count == 0 || log.EndsWith("crit "))
            {
                await UntilAsync(() => rig.Stopped || rig.State.Current?.Unavailable.Length == 0, run);
                await rig.StopWithinASecondAsync();
                AssertSame((now.Count == 0 ? 0 : 1, log), (rig.Outcome.ExitCode, LogOf(rig)));
                return;
            }
            await rig.RestAsync();
            var hasNews = !isReady || now.Count < off.Count || now.Any(l => l.Value.Reason != off[l.Key].Reason);
            now = hasNews ? now : off;
            var current = rig.State.Current!;
            Assert.Equal(
                now.Select(l => (l.Key, l.Value.Reason, l.Value.Box)),
                current.Unavailable.Select(l => (l.Definition.Name, l.Reason, l.Extent?.Published[0].Box))
            );
            AssertSame(
                (says.ContainsValue("busy") ? 5.0 : 60.0, log),
                (rig.Clock.Waits.Single().TotalSeconds, LogOf(rig))
            );
            AssertSame((!hasNews, 0, 0L), (ReferenceEquals(before, current), rig.Outcome.ExitCode, current.Revision));
            Assert.Equal(_layers.Except(now.Keys), rig.Drawn);
            (off, isReady) = (now, true);
        }

        void AssertSame<T>(T expected, T actual) => Assert.Equal((run, expected), (run, actual));
    }

    private static string LogOf(LoopRig rig) => string.Concat(rig.Lines.Select(l => l.Split(' ')[1] + " "));
}
