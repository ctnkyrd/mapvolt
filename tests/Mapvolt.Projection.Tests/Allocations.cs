namespace Mapvolt.Projection.Tests;

internal static class Allocations
{
    /// <summary>
    /// The fewest bytes that one of five runs allocates on this thread. The runtime sometimes allocates in one run for
    /// itself. What the code allocates is there in every run.
    /// </summary>
    public static long Least(Action run)
    {
        var least = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            run();
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return least;
    }
}
