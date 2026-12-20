namespace Mapvolt.Host.Tests;

/// <summary>
/// The check sits in front of every read of every map, so asking whether a source is refused allocates nothing, with
/// and without a refused source. Counted on this thread only, after a warm-up; the least of several rounds counts,
/// because tiered compilation can replace the code in the middle of a round.
/// </summary>
public sealed class RefusalAllocationTests
{
    private const int Calls = 10_000;
    private const int Rounds = 7;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Asking_whether_a_source_is_refused_allocates_nothing(bool oneIsRefused)
    {
        var state = new ServerState();
        if (oneIsRefused)
        {
            state.SourceSilent("city");
            Assert.True(state.Refuse("city"));
        }
        var (city, land) = ("city", "land");
        var refused = 0;
        for (var i = 0; i < 3 * Calls; i++)
        {
            refused += Ask(state, city, land);
        }

        var least = long.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Calls; i++)
            {
                refused += Ask(state, city, land);
            }
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(oneIsRefused ? (3 * Calls) + (Rounds * Calls) : 0, refused);
        Assert.True(least == 0, $"{2 * Calls:N0} questions allocated {least:N0} bytes in the best of {Rounds} rounds.");
    }

    private static int Ask(ServerState state, string city, string land) =>
        (state.IsRefused(city) ? 1 : 0) + (state.IsRefused(land) ? 1 : 0);
}
