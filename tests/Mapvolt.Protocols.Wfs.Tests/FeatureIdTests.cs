using System.Text;
using System.Xml;
using Mapvolt.Core;

namespace Mapvolt.Protocols.Wfs.Tests;

/// <summary>Ids of features: valid as xml:id, readable back, and never the same for two keys of a layer.</summary>
public sealed class FeatureIdTests
{
    private static CompiledLayer Layer(string name, int parts) =>
        Samples.Layer(name, key: [.. Enumerable.Range(0, parts).Select(i => $"k{i}")]);

    /// <summary>From the texts of an error and from a row of a page: always the same.</summary>
    private static string Id(string layer, params string?[] key)
    {
        var id = FeatureId.Of(Layer(layer, key.Length), [.. key]);
        Assert.Equal(id, Written(layer, key));
        return id;
    }

    /// <summary>The key of the second row, with a column to write behind it that is no part of the id.</summary>
    private static string Written(string layer, params string?[] key)
    {
        using var rows = FakeChunk.Of(Row.Of([.. key.Select(_ => "other"), "value"]), Row.Of([.. key, "value"]));
        var output = new ExactTarget();
        FeatureId.Write(Layer(layer, key.Length), rows, 1, output);
        return Encoding.UTF8.GetString(output.Written);
    }

    [Theory]
    [InlineData("parcels", "1", "parcels.1")]
    [InlineData("parcels", "-5", "parcels.-5")] // the rule for the start of a name does not count here
    [InlineData("parcels", "\u0301", "parcels.\u0301")]
    [InlineData("parcels", "1.10", "parcels.1_x002E_10")]
    [InlineData("parcels", "2026-12-03 22:05:09", "parcels.2026-12-03_x0020_22_x003A_05_x003A_09")]
    [InlineData("parcels", "a_xb", "parcels.a_x005F_xb")]
    [InlineData("parcels", "İlçe", "parcels.İlçe")]
    [InlineData("parcels", "\U0001F600", "parcels._x0001F600_")]
    [InlineData("parcels", "\\xDEAD", "parcels._x005C_xDEAD")] // a bytea
    [InlineData("parcels", "", "parcels.")]
    [InlineData("a_x0020_b", "1", "a_x0020_b.1")] // a layer name is never escaped
    [InlineData("_Parcels-2", "1", "_Parcels-2.1")]
    public void An_id_is_the_layer_and_the_escaped_key(string layer, string key, string expected)
    {
        Assert.Equal(expected, Id(layer, key));
        Assert.Equal(expected, XmlConvert.VerifyNCName(expected));
        Assert.Equal(key, XmlConvert.DecodeName(expected[(layer.Length + 1)..]));
    }

    [Fact]
    public void Parts_of_a_key_are_joined_by_dots()
    {
        Assert.Equal("visits.7.2026-12-03", Id("visits", "7", "2026-12-03"));
        Assert.Equal("visits..7", Id("visits", "", "7"));
        Assert.Equal("visits.7.", Id("visits", "7", ""));
        Assert.Equal("visits.a_x002E_b.c", Id("visits", "a.b", "c"));
        Assert.Equal("visits.a.b_x002E_c", Id("visits", "a", "b.c"));
    }

    [Fact]
    public void Random_keys_are_valid_read_back_and_never_meet()
    {
        var random = new Random(20261214);
        var keys = new HashSet<(string First, string Second)>();
        for (var i = 0; i < 5_000; i++)
        {
            keys.Add((RandomText.Name(random), random.Next(10) == 0 ? "" : RandomText.Name(random)));
        }

        var ids = keys.ToDictionary(key => Id("visits", key.First, key.Second), StringComparer.Ordinal); // throws for equal ones

        Assert.All(ids, pair =>
        {
            var parts = XmlConvert.VerifyNCName(pair.Key).Split('.');
            Assert.Equal(3, parts.Length);
            Assert.Equal(pair.Value, (XmlConvert.DecodeName(parts[1]), XmlConvert.DecodeName(parts[2])));
        });
    }

    [Theory]
    [InlineData(null, "7")]
    [InlineData("7", null)]
    [InlineData(null, null)]
    public void A_key_without_a_value_is_an_error_that_names_the_layer(string? first, string? second)
    {
        AssertNoKey(Assert.Throws<WfsException>(() => FeatureId.Of(Layer("visits", 2), [first, second])), "visits");
        AssertNoKey(Assert.Throws<WfsException>(() => Written("visits", first, second)), "visits");
    }

    [Fact]
    public void Ids_of_a_page_cost_no_objects()
    {
        const int count = 1_000;
        var layer = Layer("visits", 2);
        using var rows = FakeChunk.Of(Row.Of(["1.10", "İlçe_x \U0001F600"]));
        var output = new ExactTarget(capacity: 1 << 20);
        FeatureId.Write(layer, rows, 0, output);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
        {
            FeatureId.Write(layer, rows, 0, output);
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(bytes, 0, count * 8); // the smallest object takes 24 bytes
    }

    /// <summary>The whole error, also for the writers.</summary>
    internal static void AssertNoKey(WfsException error, string layer)
    {
        Assert.Equal("OperationProcessingFailed", error.Code);
        Assert.Equal(500, error.Status); // only the operator can help
        Assert.Equal("GetFeature", error.Locator);
        Assert.Equal(
            $"Layer {layer}: a row has no value in its key, so it has no id. Ask the operator to choose another key.",
            error.Message
        );
    }
}
