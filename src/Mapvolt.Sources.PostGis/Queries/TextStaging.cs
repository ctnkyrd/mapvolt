using System.Buffers;
using Mapvolt.Core;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>
/// The values of the rows that are being read, one <see cref="TextRecord"/> after the other in a block of the lease.
/// The block grows before a value is read, so a value of many MB meets the limit of the request and not the memory of
/// the server.
/// </summary>
/// <param name="mostRows">Of a chunk, and the one that did not fit into it.</param>
/// <param name="keptBytes">A larger block is given away with its row and not kept for the next ones.</param>
/// <param name="rent">Counts a block and rents it, or says that the request may not have it.</param>
internal sealed class TextStaging(int mostRows, int keptBytes, Func<long, ValueTask<INativeBlock>> rent) : IDisposable
{
    private const int FirstBytes = 64 * 1024;
    private const int MostSpare = 1024 * 1024;

    private readonly int[] _starts = ArrayPool<int>.Shared.Rent(mostRows);
    private INativeBlock? _block;
    private long _size;
    private int _record; // where the record of the current row starts

    /// <summary>All records, with the one that is being written.</summary>
    public int Bytes { get; private set; }

    public ReadOnlySpan<int> Starts => _starts;

    /// <summary>Where the caller writes the text for which it asked last. Another one after every growth.</summary>
    public INativeBlock Block => _block!;

    public ValueTask StartRowAsync(int row, int columns)
    {
        _record = _starts[row] = Bytes;
        return AddAsync((long)columns * TextRecord.NumberBytes);
    }

    /// <summary>Makes room for a text at the end. It nearly always exists, and then nothing is awaited.</summary>
    public ValueTask AddAsync(long length)
    {
        if (Bytes + length > _size)
        {
            return GrowAsync(Bytes + length);
        }

        Bytes += (int)length;
        return ValueTask.CompletedTask;
    }

    /// <summary>The text of this column ends here, or it has none.</summary>
    public void EndColumn(int column, bool isNull) =>
        TextRecord.WriteEnd(_block!.Span[_record..], column, Bytes - _record, isNull);

    /// <summary>Drops the rows before this one, which becomes the first.</summary>
    public void KeepFrom(int row)
    {
        var start = _starts[row];
        _block!.Span[start..Bytes].CopyTo(_block.Span);
        (Bytes, _starts[0]) = (Bytes - start, 0);
    }

    public void Clear() => Bytes = 0;

    /// <summary>The first bytes in a block that belongs to the caller. A large one is not copied: it exists only once.</summary>
    public async ValueTask<INativeBlock> TakeAsync(int bytes)
    {
        if (bytes == Bytes && bytes > keptBytes)
        {
            var whole = _block!;
            (_block, _size, Bytes) = (null, 0, 0);
            return whole;
        }

        var copy = await rent(bytes).ConfigureAwait(false);
        _block!.Span[..bytes].CopyTo(copy.Span);
        return copy;
    }

    public void Dispose()
    {
        _block?.Dispose();
        _block = null;
        ArrayPool<int>.Shared.Return(_starts);
    }

    /// <summary>
    /// While the bytes are copied the request holds both blocks, so a large one gets little more than is needed. Doubling
    /// it would take three times the row.
    /// </summary>
    private async ValueTask GrowAsync(long needed)
    {
        var wanted = Math.Min(Math.Max(FirstBytes, _size * 2), needed + MostSpare);
        var size = Math.Max(needed, Math.Min(wanted, int.MaxValue));
        var larger = await rent(size).ConfigureAwait(false);
        if (_block is not null)
        {
            _block.Span[..Bytes].CopyTo(larger.Span);
            _block.Dispose();
        }

        (_block, _size, Bytes) = (larger, size, (int)needed);
    }
}
