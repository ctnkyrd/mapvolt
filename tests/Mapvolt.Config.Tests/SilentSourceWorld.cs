using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Reflection;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Several databases behind one document. A test says which question is not answered, and afterwards sees every
/// question that was asked.
/// </summary>
internal sealed class SilentSourceWorld : IVectorSources
{
    /// <summary>What a source knew before and what it knows now differ in this number of rows.</summary>
    public const long RowsBefore = 1000;

    public const long RowsNow = 2000;

    private readonly ConcurrentQueue<LayerDefinition> _asked = new();
    private readonly ConcurrentDictionary<string, string> _failed = new(StringComparer.Ordinal);
    private ImmutableArray<LayerDefinition> _layers = [];

    /// <summary>The error instead of an answer. Null: the source answers.</summary>
    public Func<LayerDefinition, ErrorKind?> Silence { get; set; } = _ => null;

    /// <summary>The message of that error. Like the real one it names the layer, so a test sees whose message it is.</summary>
    public Func<LayerDefinition, string> Message { get; set; } =
        layer => $"Source {layer.Source}, layer {layer.Name}: the database does not answer. Try again later.";

    /// <summary>The answer of a source that answers.</summary>
    public Func<LayerDefinition, LayerFacts> Answer { get; set; } = _ => Facts(RowsNow);

    public Func<LayerDefinition, TimeSpan> Delay { get; set; } = _ => TimeSpan.Zero;

    /// <summary>The names of the layers that were asked for, sorted. A layer that was asked for twice is there twice.</summary>
    public string[] Asked => [.. _asked.Select(l => l.Name).Order(StringComparer.Ordinal)];

    public string[] AskedOf(string source) =>
        [.. _asked.Where(l => l.Source == source).Select(l => l.Name).Order(StringComparer.Ordinal)];

    public static LayerFacts Facts(long rows) =>
        FakeSource.Facts([
            new AttributeColumn("id", AttributeType.Int64, []),
            new AttributeColumn("class", AttributeType.Text, []),
            new AttributeColumn("lanes", AttributeType.Int32, []),
        ]) with
        {
            EstimatedRows = rows,
            Warnings = ["A warning of the source itself."],
        };

    /// <summary>A world in which these sources give this error for every layer, and all others answer.</summary>
    public static SilentSourceWorld Without(ErrorKind kind, params string[] sources) =>
        new() { Silence = layer => sources.Contains(layer.Source) ? kind : null };

    public IVectorSource Get(string name) =>
        new FakeSource
        {
            Behaviour = async (layer, ct) =>
            {
                Assert.Equal(name, layer.Source);
                _asked.Enqueue(layer);
                if (Delay(layer) is var delay && delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct);
                }

                if (Silence(layer) is not { } kind)
                {
                    return Answer(layer);
                }

                var message = Message(layer);
                _failed[layer.Name] = message;
                throw new MapvoltException(kind, message);
            },
        };

    public async Task<CompileResult> Compile(
        string text,
        RunningConfiguration? running,
        long revision = 2,
        CancellationToken? ct = null
    )
    {
        var document = Parse(text);
        _layers = document.Layers;
        return await SnapshotCompiler.CompileAsync(
            document,
            revision,
            this,
            new FakeProjection(),
            ct ?? TestContext.Current.CancellationToken,
            running
        );
    }

    // ---- the texts, after a compile ----

    /// <summary>The message of the first layer of this source, in the order of the document, that was asked and failed.</summary>
    private string FirstMessage(string source) =>
        _failed[_layers.First(l => l.Source == source && _failed.ContainsKey(l.Name)).Name];

    /// <summary>
    /// The error of a layer that is new or changed. Which layers of a dead source were still asked depends on the
    /// threads, so the message comes from what this world saw: its own if the layer was asked, otherwise the first.
    /// </summary>
    public string Refused(string layer)
    {
        var source = _layers.Single(l => l.Name == layer).Source;
        var message = _failed.TryGetValue(layer, out var own) ? own : FirstMessage(source);
        return $"layers.{layer}: this layer is new or changed, and its table cannot be checked now. {message}";
    }

    public string Kept(string source, int layers) =>
        $"sources.{source}: {(layers == 1 ? "1 layer keeps what is known about its table." : $"{layers} layers keep what is known about their tables.")} {FirstMessage(source)}";

    /// <summary>What runs: this document, compiled while every source answered <see cref="RowsBefore"/>.</summary>
    public static async Task<RunningConfiguration> Running(string text)
    {
        var world = new SilentSourceWorld { Answer = _ => Facts(RowsBefore) };
        var result = await world.Compile(text, null, revision: 1);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return new RunningConfiguration(Parse(text), result.Snapshot);
    }

    public static ConfigurationDocument Parse(string text)
    {
        var result = ConfigurationDocument.Parse(text);
        Assert.True(result.IsValid, string.Join("\n", result.Errors) + "\n" + text);
        return result.Document;
    }

    // ---- documents ----

    /// <summary>Line 3 is <c>city</c>, line 4 <c>land</c>, line 6 the first layer.</summary>
    public const string Head =
        "version: 1\nsources:\n  city: { type: postgis, connection: env:CITY_DB }\n  land: { type: postgis, connection: env:LAND_DB }\nlayers:\n";

    /// <summary>Three lines, and those of the body. The body is indented by four spaces.</summary>
    public static string Layer(string name, string source = "city", string body = "") =>
        $"  {name}:\n    source: {source}\n    table: t.{name}\n{body}";

    public static string Filled(string colour, string when = "") =>
        $"    styles:\n      default:\n        rules:\n          - fill: \"{colour}\"\n{(when.Length == 0 ? "" : $"            when: {when}\n")}";

    /// <summary>The line in <paramref name="text"/> that starts with this, counted from 1.</summary>
    public static int LineOf(string text, string start) =>
        1 + Array.FindIndex(text.Split('\n'), l => l.StartsWith(start, StringComparison.Ordinal));

    // ---- comparing snapshots ----

    /// <summary>
    /// Everything that can be seen of an object, as text. Records with an <c>ImmutableArray</c> inside compare it by
    /// reference, so <c>Assert.Equal</c> cannot compare two snapshots.
    /// </summary>
    public static string Dump(object? value, string indent = "\n")
    {
        switch (value)
        {
            case null:
                return "null";
            case string or Uri or IPNetwork:
                return $"\"{value}\"";
            case bool or Enum:
                return $"{value}";
            case IFormattable number:
                return number.ToString(null, CultureInfo.InvariantCulture);
        }

        var inner = indent + "  ";
        if (value is IDictionary map)
        {
            var entries = map.Keys.Cast<string>().Order(StringComparer.Ordinal);
            return string.Concat(entries.Select(k => $"{inner}{k} = {Dump(map[k], inner)}"));
        }

        var type = value.GetType();
        if (type.GetProperty("IsDefault")?.GetValue(value) is true)
        {
            return "(default)";
        }

        if (value is IEnumerable list)
        {
            return "[" + string.Concat(list.Cast<object?>().Select(i => inner + Dump(i, inner))) + "]";
        }

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(properties);
        return type.Name + string.Concat(properties.Select(p => $"{inner}{p.Name}: {Dump(p.GetValue(value), inner)}"));
    }
}
