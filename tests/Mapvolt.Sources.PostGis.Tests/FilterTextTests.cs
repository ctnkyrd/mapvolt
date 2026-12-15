using System.Xml;
using Mapvolt.Core;
using Mapvolt.Testing;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>Texts that PostgreSQL cannot hold. They are a mistake of the request and say nothing about the source.</summary>
public sealed class FilterTextTests
{
    /// <summary>By number: the runner would turn half of a pair into U+FFFD on its way to the test.</summary>
    private static readonly string[] _texts = ["a\0b", "\0", "a\ud800", "\udc00b", "\udc00\ud800"];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_text_that_PostgreSQL_cannot_hold_is_refused(int text)
    {
        var value = _texts[text];
        TestDatabase.ConnectionString();
        await ReaderDatabase.RunAsync(
            """
            DROP TABLE IF EXISTS reader_tests.texts;
            DROP TYPE IF EXISTS reader_tests.shade;
            CREATE TYPE reader_tests.shade AS ENUM ('light', 'dark');
            CREATE TABLE reader_tests.texts (id int PRIMARY KEY, name text, shade reader_tests.shade, geom geometry(Point, 3857));
            INSERT INTO reader_tests.texts VALUES (1, 'a', 'light', 'SRID=3857;POINT(1 1)'), (2, '🗺', 'dark', 'SRID=3857;POINT(2 2)');
            """
        );
        var layer = Layers.Layer("reader_tests.texts");
        RowFilter[] filters =
        [
            new Compare("name", CompareOperator.NotEqual, value),
            new Compare("shade", CompareOperator.Equal, value),
            new AnyOf("name", ["a", value]),
        ];
        foreach (var filter in filters)
        {
            var error = await Assert.ThrowsAsync<MapvoltException>(() =>
                Layers.ReadAsync(layer with { Filter = filter })
            );

            Assert.Equal(ErrorKind.InvalidParameter, error.Kind);
            Assert.Contains("column", error.Message, StringComparison.Ordinal);
            XmlConvert.VerifyXmlChars(error.Message); // the message goes into an XML answer
        }

        // A pair is one letter and stays allowed.
        var map = await Layers.ReadAsync(layer with { Filter = new Compare("name", CompareOperator.Equal, "🗺") });
        Assert.Equal([2L], map.Ids());
    }
}
