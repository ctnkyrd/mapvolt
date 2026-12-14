using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace Mapvolt.Sources.PostGis.Decoding;

/// <summary>
/// Reads one geometry from bytes that may be truncated or malicious. It never leaves its span and throws
/// nothing: after the first fault <see cref="Failed"/> is set and every further read gives zero, so all loops end.
/// </summary>
internal ref struct ByteCursor(ReadOnlySpan<byte> bytes)
{
    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private int _position;

    public bool Failed { get; private set; }

    public readonly int Remaining => _bytes.Length - _position;

    public void Fail()
    {
        Failed = true;
        _position = _bytes.Length;
    }

    public byte Byte()
    {
        if (_position < _bytes.Length)
        {
            return _bytes[_position++];
        }

        Fail();
        return 0;
    }

    public ReadOnlySpan<byte> Take(long count)
    {
        if (count < 0 || count > Remaining)
        {
            Fail();
            return default;
        }

        var part = _bytes.Slice(_position, (int)count);
        _position += (int)count;
        return part;
    }

    public uint UInt32(bool littleEndian)
    {
        var part = Take(sizeof(uint));
        return part.IsEmpty ? 0
            : littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(part)
            : BinaryPrimitives.ReadUInt32BigEndian(part);
    }

    /// <summary>
    /// A count is believed only if the bytes that are left can hold that many items. So nothing is ever
    /// allocated or looped for a number that somebody made up.
    /// </summary>
    public int Checked(ulong count, int smallestItem)
    {
        if (count <= (ulong)(Remaining / smallestItem))
        {
            return (int)count;
        }

        Fail();
        return 0;
    }

    /// <summary>Base 128, lowest bits first, at most 64 bits.</summary>
    public ulong VarUInt()
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var part = Byte();
            value |= (ulong)(part & 0x7F) << shift;
            if (part < 0x80)
            {
                return value;
            }
        }

        Fail();
        return 0;
    }

    /// <summary>Zigzag: 0, -1, 1, -2, 2 ...</summary>
    public long VarInt()
    {
        var value = VarUInt();
        return (long)(value >> 1) ^ -(long)(value & 1);
    }

    /// <summary>Steps over numbers without reading them: each ends with a byte below 128.</summary>
    public void SkipVarInts(long count)
    {
        while (count >= Vector128<byte>.Count && Remaining >= Vector128<byte>.Count)
        {
            var block = Vector128.Create(_bytes.Slice(_position, Vector128<byte>.Count));
            count -= Vector128<byte>.Count - BitOperations.PopCount(block.ExtractMostSignificantBits());
            _position += Vector128<byte>.Count;
        }

        while (count > 0 && !Failed)
        {
            if (Byte() < 0x80)
            {
                count--;
            }
        }
    }
}
