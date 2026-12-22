using Mapvolt.Core;
using static Mapvolt.Config.Tests.DraftReader;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Foreign input: everybody who may create a table chooses its name, and the names go into the draft and its
/// comments. 5,000 drafts are made from the random names of 25,000 tables and at least 15,000 random comments. Each draft
/// holds exactly the layers that were meant, or the name was refused before. The seed is fixed, and a failure names
/// the draft.
/// </summary>
[Trait("Package", "Draft")]
public sealed class DraftFuzzTests
{
    private const int Seed = 20261222;

    private static readonly string[] Pieces =
    [
        .. "\n|\r|\r\n|\u0085|\u2028|\u2029|\u000b|\u000c|\0|\t|\u001b|\u007f".Split('|'),
        .. "\ufeff|\u202e|\u202d|\u2066|\u2069|\u200b|\u200f|\u00ad|\ue000|\u0378|\uffff|\ud800|\udc00".Split('|'),
        .. "\U000e0001|\U0010ffff|\ud83d\ude00|\u00a0|\u3000|\u0301|\u3164|\ufe0f|\u212a|ı|İ|ş|ğ|ß|д|道".Split('|'),
        .. "\"|'|\\|\\\"|\\n|\\u000a|\\x0a|#| #|: |:|, |- |? |&a|*a|!x |!!map |{|}|[|]|%|@|`|~|<<: |=".Split('|'),
        .. "---|...|\n---\n|\n...\n|%YAML 1.1|null|true|0|-1|1e9| |  |.|_|__|-|_2|$(x)|{0}|layers:|mvk1|MVK1_|mvk1_".Split(
            '|'
        ),
        "\nlayers:\n  x:\n    table: a.b\n",
        "\n    filter: { a: 1 }\n",
        "\n    access: {}\n",
        "\u2028clients: { x: {} }\u2028",
        "\"\n    srid: 3857\n    #",
        Body,
        Body[..21],
        Body[21..],
        AccessKey,
    ];

    private static string Text(Random random, int mostPieces)
    {
        string[] words = ["", "a", "roads", "Yapı", "public", "2024", "geom"];
        var text = words[random.Next(words.Length)];
        for (var i = random.Next(mostPieces + 1); i > 0; i--)
        {
            var piece =
                random.Next(8) == 0 ? ((char)random.Next(0x10000)).ToString() : Pieces[random.Next(Pieces.Length)];
            text = text.Insert(random.Next(3) == 0 ? random.Next(text.Length + 1) : text.Length, piece);
        }

        return text;
    }

    [Fact]
    public void Random_names_and_comments_never_change_the_document()
    {
        var random = new Random(Seed);
        var held = 0;
        for (var number = 0; number < 5_000; number++)
        {
            var layers = new List<DraftLayer>();
            for (var i = 0; i < 5; i++)
            {
                var (schema, table, geometry) = (Text(random, 1), Text(random, 3), Text(random, 1));
                var kind = random.Next(5) is < 4 and var k ? (GeometryKind?)k : null;
                int? srid = random.Next(3) == 0 ? random.Next(1, 1_000_000) : null;
                var note = Text(random, 6);
                var canHold = Draft.CanHold(schema, table, geometry);
                Assert.True(
                    canHold == DraftReader.CanHold(schema, table, geometry),
                    $"CanHold says {canHold}: {Show($"{schema} | {table} | {geometry}")}"
                );
                if (canHold)
                {
                    layers.Add(new DraftLayer(schema, table, geometry, srid, kind, [note]));
                }
            }

            held += layers.Count;
            string[] texts = [Text(random, 6), Text(random, 6), Text(random, 6)];
            var all = texts.Concat(layers.Select(l => $"{l.Schema}.{l.Table}.{l.Geometry} {l.Notes[0]}"));
            var context = $"Draft {number} (seed {Seed}): {Show(string.Join(" | ", all))}";
            string? text = null;
            var failure = Record.Exception(() =>
                text = Draft.Write(Connection, [texts[0]], [.. layers], [new([texts[1]], [texts[2]])])
            );
            Assert.True(failure is null, $"{context}\n{failure}");
            Read(text, layers, context);
        }

        // Worth something only if many names of both sorts were tried.
        Assert.InRange(held, 8_000, 17_000);
    }

    /// <summary>
    /// A YAML reader joins the halves of a surrogate pair by rules of its own, so half a pair beside a whole one can come
    /// back as other signs. 20,000 names of up to four halves: what is held is written and read back.
    /// </summary>
    [Fact]
    public void Half_of_a_surrogate_pair_is_never_held()
    {
        var random = new Random(1);
        for (var number = 0; number < 20_000; number++)
        {
            var signs = new char[random.Next(1, 5)];
            for (var i = 0; i < signs.Length; i++)
            {
                signs[i] = (char)(random.Next(5) == 0 ? 'a' : random.Next(0xd800, 0xe000));
            }

            var name = new string(signs);
            var canHold = Draft.CanHold("a", name, "g");
            Assert.True(canHold == DraftReader.CanHold("a", name, "g"), $"CanHold says {canHold}: {Show(name)}");
            if (canHold)
            {
                Read(Write(Layer("a", name)), [Layer("a", name)], Show(name));
            }
        }
    }
}
