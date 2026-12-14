using System.Buffers.Binary;

namespace Mapvolt.Sources.PostGis.Queries;

/// <summary>
/// The values of one row as bytes: first one number per column, the place where its text ends, counted from the start
/// of the record, then the texts. A NULL has no text, and its number is the complement of the place.
/// </summary>
internal static class TextRecord
{
    public const int NumberBytes = sizeof(int);

    public static void WriteEnd(Span<byte> record, int column, int end, bool isNull) =>
        BinaryPrimitives.WriteInt32LittleEndian(record[(column * NumberBytes)..], isNull ? ~end : end);

    /// <summary>False: NULL.</summary>
    public static bool TryRead(ReadOnlySpan<byte> record, int columns, int column, out ReadOnlySpan<byte> text)
    {
        var start = column == 0 ? columns * NumberBytes : End(record, column - 1, out _);
        var end = End(record, column, out var isNull);
        text = record[start..end];
        return !isNull;
    }

    private static int End(ReadOnlySpan<byte> record, int column, out bool isNull)
    {
        var number = BinaryPrimitives.ReadInt32LittleEndian(record[(column * NumberBytes)..]);
        isNull = number < 0;
        return isNull ? ~number : number;
    }
}
