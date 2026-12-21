using System.Globalization;
using System.Numerics;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Xml;
using System.Xml.Linq;
using Mapvolt.Core;
using static Mapvolt.Protocols.Wfs.Tests.ValueAnswers;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>
/// Mutated forms and random bytes in every checked type. A second JSON parser, unrelated to System.Text.Json, reads each
/// page as well. Whether a value fits is decided here by regular expressions and big integers, not by the server.
/// </summary>
public sealed partial class ValueFuzzTests
{
    private const int Seed = 20261220;
    private const int Each = 10_000; // [target]
    private const int Longest = 40;
    private const int Batch = 250;
    private const string Alphabet = "0123456789+-.eETZ:\",{}[] \\";

    private static readonly BigInteger _decimalLimit = BigInteger.Pow(10, FormLimits.DecimalDigits);
    private static readonly XNamespace _gml = "http://www.opengis.net/gml/3.2";

    private static readonly Dictionary<AttributeType, string[]> _forms = new()
    {
        [AttributeType.Boolean] = ["true", "false"],
        [AttributeType.Int32] = ["0", "-7", "2147483647", "-2147483648", "1000000000"],
        [AttributeType.Int64] = ["9223372036854775807", "-9223372036854775808", "2147483648", "-0"],
        [AttributeType.Decimal] =
        [
            "0.0",
            "-12.000001",
            "1234567890123456.00000001",
            "NaN",
            "-Infinity",
            new string('9', FormLimits.DecimalDigits),
        ],
        [AttributeType.Double] = ["1.5e-07", "1e+100", "-0", "1.7976931348623157e308", "1E-05", "NaN", "Infinity"],
        [AttributeType.Date] = ["2026-12-14", "12026-01-01"],
        [AttributeType.Time] = ["23:59:59.999999", "00:00:00"],
        [AttributeType.LocalDateTime] = ["2026-12-14T09:30:00.5", "2026-12-14T09:30:00"],
        [AttributeType.Instant] = ["2026-12-14T09:30:00Z", "2026-12-14T09:30:00.123456Z"],
        [AttributeType.Json] =
        [
            "{\"a\":[1,2.5,\"x\"],\"b\":null}",
            "[true,false]",
            "\"s\\u00e9\"",
            "\"\\ud83d\\ude00\"", // a pair of escapes: one byte less can leave half of it
            "-1.5e+3",
            " {} ",
            new string('[', FormLimits.JsonDepth) + new string(']', FormLimits.JsonDepth),
            // One level too deep: a space inserted, or a bracket replaced by itself, keeps it so.
            new string('[', FormLimits.JsonDepth + 1) + new string(']', FormLimits.JsonDepth + 1),
            string.Concat(Enumerable.Repeat("{\"a\":[", FormLimits.JsonDepth / 2))
                + string.Concat(Enumerable.Repeat("]}", FormLimits.JsonDepth / 2)),
        ],
    };

    public static TheoryData<AttributeType> Types => [.. Checked];

    [Theory]
    [MemberData(nameof(Types))]
    public void Mutated_and_random_values_keep_the_page_whole(AttributeType type)
    {
        var random = new Random(Seed);
        var forms = _forms[type].Select(Encoding.UTF8.GetBytes).ToArray();
        var inputs = Enumerable
            .Range(0, Each)
            .Select(_ => Mutate(random, forms[random.Next(forms.Length)]))
            .Concat(Enumerable.Range(0, Each).Select(_ => RandomBytes(random)));
        var refused = new List<string>();
        var fitting = 0;

        foreach (var batch in inputs.Chunk(Batch))
        {
            CheckGeoJson(type, batch, refused);
            CheckGml(type, batch);
            fitting += batch.Count(input => Fits(type, input));
        }

        Assert.InRange(fitting, 20, Each); // or the test says nothing about values that fit

        TestContext.Current.TestOutputHelper?.WriteLine($"{type}: {fitting} of {2 * Each} fit");
        foreach (var value in refused)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{type}: the second parser refused {value}");
        }
    }

    private static void CheckGeoJson(AttributeType type, byte[][] inputs, List<string> refused)
    {
        var page = PageOf(type, inputs).Write(layout => new GeoJsonWriter(layout));
        var features = JsonDocument.Parse(page).RootElement.GetProperty("features").EnumerateArray().ToList();
        Assert.Equal(inputs.Length, features.Count);
        for (var i = 0; i < inputs.Length; i++)
        {
            var value = Assert.Single(features[i].GetProperty("properties").EnumerateObject());
            Assert.Equal(("value", $"samples.{i}"), (value.Name, features[i].GetProperty("id").GetString()));
            AssertGeoJsonValue(type, inputs[i], value.Value);
        }

        if (ReadAsXml(page) is { } whole)
        {
            AssertOnlyValue(whole, inputs.Length);
            return;
        }
        // Find the values that the second parser refuses, one page each.
        for (var i = 0; i < inputs.Length; i++)
        {
            var single = PageOf(type, [inputs[i]]).Write(layout => new GeoJsonWriter(layout));
            if (ReadAsXml(single) is { } one)
            {
                AssertOnlyValue(one, 1);
                continue;
            }
            var written = features[i].GetProperty("properties").GetProperty("value").GetRawText();
            Assert.True(
                written.Contains("\\u", StringComparison.Ordinal) || Allowed(written) != written,
                $"The second parser refused {type} {Show(inputs[i])}, written as {written}"
            );
            refused.Add($"{Show(inputs[i])} written as {written}");
        }
    }

    private static void AssertGeoJsonValue(AttributeType type, byte[] input, JsonElement value)
    {
        var text = Encoding.Latin1.GetString(input); // what is not ASCII cannot fit
        if (!Fits(type, input))
        {
            if (type == AttributeType.Json)
            {
                AssertString(value, input);
            }
            else
            {
                Assert.True(value.ValueKind == JsonValueKind.Null, $"{type} {Show(input)} is {value.GetRawText()}");
            }
        }
        else if (type == AttributeType.Json)
        {
            Assert.Equal(
                text.Trim(' ', '\t', '\n', '\r'),
                Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(value.GetRawText()))
            );
        }
        else if (
            type is AttributeType.Date or AttributeType.Time or AttributeType.LocalDateTime or AttributeType.Instant
        )
        {
            Assert.Equal(text, value.GetString());
        }
        else
        {
            Assert.Equal(text, value.GetRawText());
        }
    }

    private static void CheckGml(AttributeType type, byte[][] inputs)
    {
        var page = PageOf(type, inputs).Write(layout => new GmlWriter(layout));
        var features = XDocument
            .Parse(page, LoadOptions.PreserveWhitespace)
            .Root!.Elements(SchemaRules.WfsNs + "member")
            .Select(member => member.Elements().Single())
            .ToList();
        Assert.Equal(inputs.Length, features.Count);
        for (var i = 0; i < inputs.Length; i++)
        {
            Assert.Equal($"samples.{i}", (string?)features[i].Attribute(_gml + "id"));
            var children = features[i].Elements().ToList();
            Assert.All(children, child => Assert.Equal(Ours + "value", child.Name));
            var text = Encoding.Latin1.GetString(inputs[i]);
            var word = type == AttributeType.Double ? XsdWord(text) : null;
            if (type == AttributeType.Json)
            {
                AssertText(children.SingleOrDefault(), inputs[i]);
            }
            else if (Fits(type, inputs[i]) || word is not null)
            {
                Assert.Equal(word ?? text, Assert.Single(children).Value);
            }
            else
            {
                Assert.True(children.Count == 0, $"{type} {Show(inputs[i])} is {children.FirstOrDefault()}");
            }
        }
    }

    /// <summary>The oracle. Regular expressions with [0-9] and \z, big integers for ranges, double.Parse for Double.</summary>
    private static bool Fits(AttributeType type, byte[] input)
    {
        if (type == AttributeType.Json)
        {
            return JsonFits(input);
        }
        var text = Encoding.Latin1.GetString(input);
        return type switch
        {
            AttributeType.Boolean => text is "true" or "false",
            AttributeType.Int32 => IntegerForm().IsMatch(text) && Within(text, int.MinValue, int.MaxValue),
            AttributeType.Int64 => IntegerForm().IsMatch(text) && Within(text, long.MinValue, long.MaxValue),
            AttributeType.Decimal => DecimalForm().IsMatch(text)
                && BigInteger.Abs(BigInteger.Parse(text.Split('.')[0], CultureInfo.InvariantCulture)) < _decimalLimit,
            AttributeType.Double => DoubleForm().IsMatch(text)
                && double.IsFinite(double.Parse(text, CultureInfo.InvariantCulture)),
            AttributeType.Date => DateForm().IsMatch(text),
            AttributeType.Time => TimeForm().IsMatch(text),
            AttributeType.LocalDateTime => LocalForm().IsMatch(text),
            AttributeType.Instant => InstantForm().IsMatch(text),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    /// <summary>Not independent of the server's parser, so the second parser and the stored pages back it up.</summary>
    private static bool JsonFits(byte[] input)
    {
        if (!Utf8.IsValid(input))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = FormLimits.JsonDepth });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Within(string text, BigInteger least, BigInteger most)
    {
        var number = BigInteger.Parse(text, CultureInfo.InvariantCulture);
        return number >= least && number <= most;
    }

    private static string? XsdWord(string text) =>
        text == "Infinity" ? "INF"
        : text is "NaN" or "-Infinity" ? text.Replace("Infinity", "INF")
        : null;

    /// <summary>A parser that maps JSON to XML: every page reads to its end, and properties holds only value.</summary>
    private static XElement? ReadAsXml(string page)
    {
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(
                Encoding.UTF8.GetBytes(page),
                XmlDictionaryReaderQuotas.Max
            );
            return XElement.Load(reader);
        }
        catch (Exception e) when (e is XmlException or ArgumentException)
        {
            return null;
        }
    }

    private static void AssertOnlyValue(XElement root, int count)
    {
        var features = root.Element("features")!.Elements().ToList();
        Assert.Equal(count, features.Count);
        foreach (var feature in features)
        {
            Assert.Equal(
                ["type", "id", "geometry", "properties"],
                feature.Elements().Select(element => element.Name.LocalName)
            );
            Assert.Equal("value", Assert.Single(feature.Element("properties")!.Elements()).Name.LocalName);
        }
    }

    private static Page PageOf(AttributeType type, byte[][] inputs) =>
        Page.Of(
            "samples",
            Samples.Wgs84,
            GeometryPages.Wgs84,
            ["id"],
            [new("value", type)],
            [.. inputs.Select((input, i) => new Row([Encoding.UTF8.GetBytes($"{i}"), input], []))]
        );

    /// <summary>One byte inserted, removed or replaced, from the alphabet of the forms or any byte.</summary>
    private static byte[] Mutate(Random random, byte[] form)
    {
        var bytes = form.ToList();
        var other = random.Next(2) == 0 ? (byte)Alphabet[random.Next(Alphabet.Length)] : (byte)random.Next(256);
        var at = random.Next(bytes.Count + 1);
        switch (random.Next(3))
        {
            case 0:
                bytes.Insert(at, other);
                break;
            case 1 when at < bytes.Count:
                bytes.RemoveAt(at);
                break;
            default:
                bytes[Math.Min(at, bytes.Count - 1)] = other;
                break;
        }
        return [.. bytes];
    }

    private static byte[] RandomBytes(Random random)
    {
        var bytes = new byte[random.Next(Longest + 1)];
        random.NextBytes(bytes);
        return bytes;
    }

    private static string Show(byte[] input) =>
        input.Length > 80
            ? $"{input.Length} bytes"
            : $"[{Convert.ToHexString(input)}] {Encoding.UTF8.GetString(input)}";

    [GeneratedRegex(@"\A-?(0|[1-9][0-9]*)\z")]
    private static partial Regex IntegerForm();

    [GeneratedRegex(@"\A-?(0|[1-9][0-9]*)(\.[0-9]+)?\z")]
    private static partial Regex DecimalForm();

    [GeneratedRegex(@"\A-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?\z")]
    private static partial Regex DoubleForm();

    [GeneratedRegex(@"\A[0-9]{4,}-[0-9]{2}-[0-9]{2}\z")]
    private static partial Regex DateForm();

    [GeneratedRegex(@"\A[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?\z")]
    private static partial Regex TimeForm();

    [GeneratedRegex(@"\A[0-9]{4,}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?\z")]
    private static partial Regex LocalForm();

    [GeneratedRegex(@"\A[0-9]{4,}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?Z\z")]
    private static partial Regex InstantForm();
}
