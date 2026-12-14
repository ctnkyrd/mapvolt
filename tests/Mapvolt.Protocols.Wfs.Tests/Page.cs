using System.Collections.Immutable;
using System.Text;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>What a writer gets for one page.</summary>
internal sealed record Page(PageLayout Layout, Row[] Rows, bool More = false)
{
    private const string Address = "https://maps.example/wfs?SERVICE=WFS&VERSION=2.0.0";
    private static readonly UTF8Encoding _strict = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// A page of the layer, with the address of a next page. A writer may use that only if there are more rows.
    /// </summary>
    public static Page Of(
        string layer,
        Crs table,
        AnswerCrs answer,
        string[] key,
        AttributeColumn[] columns,
        Row[] rows,
        bool multi = true,
        string geometry = "geom"
    )
    {
        var compiled = Samples.Layer(layer, table, key: [.. key]);
        var facts = compiled.Facts with { Columns = [.. columns], GeometryColumn = geometry, Multi = multi };
        var layout = new PageLayout(
            compiled with
            {
                Facts = facts,
            },
            "urn:mapvolt:features",
            [.. columns],
            HasGeometry: true,
            answer,
            StartIndex: 0,
            new DateTimeOffset(2026, 12, 14, 12, 30, 0, TimeSpan.FromHours(3)), // 09:30 in UTC
            $"{Address}&REQUEST=DescribeFeatureType&TYPENAMES=mapvolt:{layer}",
            AddressOf(layer, start: 2),
            Previous: null
        );
        return new Page(layout, rows);
    }

    /// <summary>The address of a page of two rows.</summary>
    public static string AddressOf(string layer, long start) =>
        $"{Address}&REQUEST=GetFeature&TYPENAMES=mapvolt:{layer}&COUNT=2&STARTINDEX={start}";

    /// <summary>Calls a new writer as the Engine does and returns its bytes in the order of the answer.</summary>
    /// <param name="extra">Each batch has one row more than it should write, and that row cannot be written.</param>
    public string Write(Func<PageLayout, IFeatureWriter> create, int rowsPerBatch = 1_024, bool extra = false)
    {
        var writer = create(Layout);
        var (body, end, start) = (new ExactTarget(), new ExactTarget(), new ExactTarget());
        foreach (var rows in Rows.Chunk(rowsPerBatch))
        {
            WriteBatch(writer, rows, extra, body);
        }
        writer.WriteEnd(More, end);
        writer.WriteHead(Rows.Length, More, start);
        return Text([.. start.Written, .. body.Written, .. end.Written]);
    }

    public static void WriteBatch(IFeatureWriter writer, Row[] rows, bool extra, ExactTarget body)
    {
        Row[] all = extra ? [.. rows, new Row(new byte[]?[rows[0].Texts.Length], [Shape.Point("NaN NaN")])] : rows;
        using var chunk = FakeChunk.Of(all);
        using var batch = new FakeBatch(all);
        writer.WriteBatch(chunk, rows.Length, batch, batch.Answer, body);
    }

    /// <summary>Broken UTF-8 is an error, and a byte order mark stays visible.</summary>
    public static string Text(ReadOnlySpan<byte> bytes) => _strict.GetString(bytes);

    /// <summary>The page is the stored file, however its rows are cut into batches.</summary>
    /// <param name="plain">Applied to both texts before they are compared.</param>
    public void AssertIs(string file, Func<PageLayout, IFeatureWriter> create, Func<string, string>? plain = null)
    {
        var expected = Stored(file);
        foreach (var (rowsPerBatch, extra) in new[] { (1_024, false), (1_024, true), (1, false), (1, true), (2, true) })
        {
            var actual = Write(create, rowsPerBatch, extra);
            Assert.Equal(plain?.Invoke(expected) ?? expected, plain?.Invoke(actual) ?? actual);
        }
    }

    public static string Stored(string file, string folder = "pages") =>
        Text(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, folder, file)));
}
