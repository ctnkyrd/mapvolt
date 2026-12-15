using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Queries;

namespace Mapvolt.Sources.PostGis.Decoding;

/// <summary>Turns the bytes of a chunk into flat arrays: one pass counts and checks, one pass writes.</summary>
internal static class GeometryDecoder
{
    /// <summary>The SQL flattens collections, so a deeper one is damaged data.</summary>
    public const int DeepestCollection = 32;

    private static readonly GeometryKind[] _shapes = [GeometryKind.Point, GeometryKind.Line, GeometryKind.Polygon];

    /// <param name="nullIsSkipped">
    /// The query gives NULL only for surfaces that cannot be drawn. Otherwise NULL is a feature without geometry, except
    /// in a row with the mark <see cref="PostGisChunk.Surface"/>.
    /// </param>
    /// <param name="source">Name of the source, for the error text.</param>
    public static DecodeResult Decode(RawChunk chunk, bool nullIsSkipped, string source, IMemoryLease memory)
    {
        var offsets = chunk.Offsets;
        var data = chunk.Data;
        var twkb = chunk.Encoding == GeometryEncoding.Twkb;

        long features = 0;
        var total = new CountingSink();
        for (var row = 0; row < chunk.Count; row++)
        {
            var bytes = data[offsets[row]..offsets[row + 1]];
            features += Count(bytes, twkb, row, source, ref total).Features;
        }

        var batch = DecodedBatch.TryCreate(memory, features, total.Parts, total.Rings, total.Vertices)
            ?? throw new MapvoltException(
                ErrorKind.LimitReached,
                $"Source {source}: one geometry has {total.Vertices:N0} points, which is more than one map can hold. "
                    + "Zoom in, or ask the operator to split it."
            );
        try
        {
            return Write(chunk, batch, twkb, nullIsSkipped, source);
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private static DecodeResult Write(RawChunk chunk, DecodedBatch batch, bool twkb, bool nullIsSkipped, string source)
    {
        var offsets = chunk.Offsets;
        var data = chunk.Data;
        var rules = chunk.Rules;
        var sourceRow = batch.WriteSourceRow;
        var outRules = batch.WriteRules;
        var kinds = batch.WriteKinds;
        var firstPart = batch.WriteFirstPart;
        var sink = new WritingSink(batch);
        batch.WriteFirstRing[0] = 0;
        batch.WriteFirstVertex[0] = 0;

        int features = 0,
            skipped = 0,
            firstSkipped = -1;
        for (var row = 0; row < chunk.Count; row++)
        {
            var bytes = data[offsets[row]..offsets[row + 1]];
            if (bytes.IsEmpty && (nullIsSkipped || rules[row] == PostGisChunk.Surface))
            {
                Skip(row);
                continue;
            }

            var found = Kinds(bytes, twkb, row, source);
            var (rowFeatures, rowParts, rowRings, rowVertices) = (features, sink.Parts, sink.Rings, sink.Vertices);
            foreach (var kind in _shapes)
            {
                if (!found.Has(kind))
                {
                    continue;
                }

                firstPart[features] = sink.Parts;
                sink.Only = kind;
                var cursor = new ByteCursor(bytes);
                Walk(ref cursor, ref sink, twkb);
                if (sink.Parts > firstPart[features])
                {
                    kinds[features++] = kind;
                }
            }

            if (sink.OutOfRange)
            {
                sink.OutOfRange = false;
                (features, sink.Parts, sink.Rings, sink.Vertices) = (rowFeatures, rowParts, rowRings, rowVertices);
                Skip(row);
                continue;
            }

            if (features == rowFeatures)
            {
                firstPart[features] = sink.Parts;
                kinds[features++] = GeometryKind.Empty;
            }

            sourceRow[rowFeatures..features].Fill(row);
            outRules[rowFeatures..features].Fill(rules[row]);
        }

        firstPart[features] = sink.Parts;
        batch.Finish(features, sink.Parts, sink.Rings, sink.Vertices);
        return new DecodeResult(batch, skipped) { FirstSkipped = firstSkipped };

        void Skip(int row)
        {
            firstSkipped = skipped++ == 0 ? row : firstSkipped;
        }
    }

    /// <summary>What a checked row holds. Only a collection has to be walked for it.</summary>
    private static CountingSink Kinds(ReadOnlySpan<byte> bytes, bool twkb, int row, string source)
    {
        var sink = new CountingSink();
        if (bytes.IsEmpty)
        {
            return sink;
        }

        var kind = twkb ? TwkbDecoder.KindOf(bytes) : WkbDecoder.KindOf(bytes);
        if (kind != GeometryKind.Empty)
        {
            sink.BeginPart(kind);
            return sink;
        }

        return Count(bytes, twkb, row, source, ref sink);
    }

    /// <summary>Checks the structure of one row. Adds to <paramref name="total"/> and returns the row on its own.</summary>
    private static CountingSink Count(
        ReadOnlySpan<byte> bytes,
        bool twkb,
        int row,
        string source,
        ref CountingSink total
    )
    {
        var sink = new CountingSink();
        if (bytes.IsEmpty)
        {
            return sink;
        }

        var cursor = new ByteCursor(bytes);
        Walk(ref cursor, ref sink, twkb);
        if (cursor.Failed || cursor.Remaining > 0)
        {
            throw new MapvoltException(
                ErrorKind.SourceUnavailable,
                $"Source {source}: a geometry could not be read (row {row + 1} of a chunk). "
                    + "Ask the operator to check the table."
            );
        }

        total.Parts += sink.Parts;
        total.Rings += sink.Rings;
        total.Vertices += sink.Vertices;
        return sink;
    }

    private static void Walk<TSink>(ref ByteCursor cursor, ref TSink sink, bool twkb)
        where TSink : struct, IShapeSink, allows ref struct
    {
        if (twkb)
        {
            TwkbDecoder.Walk(ref cursor, ref sink);
        }
        else
        {
            WkbDecoder.Walk(ref cursor, ref sink);
        }
    }
}
