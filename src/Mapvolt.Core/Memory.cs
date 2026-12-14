namespace Mapvolt.Core;

// ---- memory: large buffers are native and belong to a lease ----
public enum MemoryShare
{
    Maps,
    Features,
    Builder,
}

public interface IMemoryBudget
{
    IMemoryLease? TryOpen(MemoryShare share, long minimumBytes);
}

public interface IMemoryLease : IDisposable
{
    bool TryGrow(long bytes); // never waits

    /// <summary>
    /// Waits while this request still has blocks to return: undecoded chunks, or an earlier
    /// layer that is being drawn. Otherwise throws one of the two errors of section 8.
    /// </summary>
    ValueTask GrowAsync(long bytes, CancellationToken ct);

    INativeBlock Rent(int bytes); // from what the lease holds; Dispose returns it

    /// <summary>
    /// The caller gave up a call that cannot be stopped, and the call returns its blocks later, perhaps after this
    /// lease is closed. They stay counted until then. Call it before the error leaves the source, from any thread,
    /// also twice. Without it, a block that is open when the lease closes is a mistake.
    /// </summary>
    void BlocksMayStay();
}

public interface INativeBlock : IDisposable
{
    Span<byte> Span { get; }
}

/// <summary>Rented together with the permit. Used by one thread at a time.</summary>
public interface ICpuSlot : IDisposable
{
    T State<T>(Func<T> create)
        where T : class, IDisposable;
}
