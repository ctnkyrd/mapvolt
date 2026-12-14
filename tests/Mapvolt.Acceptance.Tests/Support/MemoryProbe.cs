using Mapvolt.Core;

namespace Mapvolt.Acceptance.Tests.Support;

/// <summary>Measures the free memory of the maps through the contract, without knowing its size or its inside.</summary>
internal static class MemoryProbe
{
    /// <summary>The largest lease that can be opened now, to the byte. Any memory still accounted for makes it smaller.</summary>
    public static long LargestLease(IMemoryBudget budget)
    {
        var (fits, tooMuch) = (0L, 1L << 42);
        while (tooMuch - fits > 1)
        {
            var middle = fits + (tooMuch - fits) / 2;
            using var lease = budget.TryOpen(MemoryShare.Maps, middle);
            (fits, tooMuch) = lease is null ? (fits, middle) : (middle, tooMuch);
        }
        return fits;
    }
}
