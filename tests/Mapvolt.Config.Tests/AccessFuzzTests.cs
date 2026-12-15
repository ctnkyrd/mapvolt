using System.Buffers.Text;
using System.Text.RegularExpressions;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// Foreign input: the document, now with <c>clients</c> and <c>access</c>. 1,000 documents are made from one that names
/// clients, by the damage of <see cref="FuzzTests"/> and by swapping the words of rights. Each gives errors with a
/// position, or a snapshot in which nobody has a right that the text does not give. The seed is fixed.
/// </summary>
[Trait("Package", "Access")]
public sealed partial class AccessFuzzTests
{
    private const int Seed = 20261215;
    private const int Documents = 1000;

    private static readonly string Body = Base64Url.EncodeToString(
        Enumerable.Range(1, 32).Select(i => (byte)(i * 37)).ToArray()
    );

    /// <summary>No word "public" anywhere: a public right in a snapshot can only come from a word that a damage wrote.</summary>
    private const string Text = """
        version: 1
        server:
          title: Göller ve ılık su
        sources:
          city: { type: postgis, connection: "env:CITY_DB" }
        clients:
          planning: {}
          Planning: {}
          imar: {}   # Turkish office
          surveyors: {}
        layers:
          lakes:
            source: city
            table: t.lakes
            access: { planning: all, imar: map }
          rivers:
            source: city
            table: t.rivers
            services: [wms]
            access:
              Planning: map
              surveyors: map
          parcels: { source: city, table: t.parcels, access: { surveyors: features, planning: all } }
          permits:
            source: city
            table: t.permits
            access: { imar: all }
        """;

    private static readonly string[] Words =
    [
        "public",
        "Public",
        "PUBLIC",
        "planning",
        "Planning",
        "planing",
        "imar",
        "İmar",
        "surveyors",
        "map",
        "features",
        "all",
        "none",
        "access",
        "acces",
        "clients",
        "{}",
        "",
        "~",
        "[]",
        "mvk1_",
        "mvk1_" + Body,
        "MVK1_" + Body,
    ];

    [GeneratedRegex(@"\b(public|planning|Planning|imar|surveyors|map|features|all|access|clients)\b")]
    private static partial Regex Word();

    [GeneratedRegex("(?i)mvk1_[A-Za-z0-9_-]{43}")]
    private static partial Regex KeyForm();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_-]*\z")]
    private static partial Regex NameRule();

    private static string Swap(Random random, string text)
    {
        var words = Word().Matches(text);
        if (words.Count == 0)
        {
            return text;
        }

        var word = words[random.Next(words.Count)];
        return text[..word.Index] + Words[random.Next(Words.Length)] + text[(word.Index + word.Length)..];
    }

    [Fact]
    public async Task One_thousand_damaged_documents_with_clients_give_errors_or_no_right_that_the_text_does_not_give()
    {
        var start = ConfigurationDocument.Parse(Text);
        Assert.True(start.IsValid, "The document of this test is refused:\n" + string.Join("\n", start.Errors));

        var random = new Random(Seed);
        var (invalid, withClients, aboutAccess) = (0, 0, 0);
        var positions = new HashSet<(int, int)>();
        for (var number = 0; number < Documents; number++)
        {
            var text = Text;
            // One damage at a time, so that some documents stay valid and reach the snapshot.
            text = random.Next(4) == 0 ? FuzzTests.Mutate(random, text) : Swap(random, text);
            var context = $"document {number} (seed {Seed}):\n{text}";
            ParseResult result;
            try
            {
                result = ConfigurationDocument.Parse(text);
            }
            catch (Exception ex)
            {
                Assert.Fail($"{ex.GetType().Name} from Parse. {context}\n{ex}");
                return;
            }

            Assert.Equal(result.IsValid, result.Errors.IsEmpty);
            AccessKeyInTextTests.HoldsNoKey(result.Errors, Body, context);
            if (!result.IsValid)
            {
                invalid++;
                FuzzTests.CheckErrors(result.Errors, text, context);
                positions.UnionWith(result.Errors.Select(e => (e.Line, e.Column)));
                aboutAccess += result.Errors.Count(e =>
                    e.Path.StartsWith("clients", StringComparison.Ordinal)
                    || e.Path.Contains(".access", StringComparison.Ordinal)
                );
                continue;
            }

            Assert.False(KeyForm().IsMatch(text), $"A text with a key was accepted. {context}");
            var compiled = await new SilentSourceWorld().Compile(text, null);
            Assert.True(compiled.IsValid, $"{string.Join("\n", compiled.Errors)}\n{context}");
            var snapshot = compiled.Snapshot;
            LayerDefinition[] layers =
            [
                .. snapshot.InOrder.Select(l => l.Definition),
                .. snapshot.Unavailable.Select(l => l.Definition),
            ];
            Assert.Equal(result.Document.Layers.Length, layers.Length);
            if (snapshot.Clients.Count == 0)
            {
                Assert.All(layers, l => Assert.Equal([KeyValuePair.Create("public", LayerRights.All)], l.Access));
                continue;
            }

            withClients++;
            foreach (var client in snapshot.Clients)
            {
                Assert.Matches(NameRule(), client);
                Assert.False(client.Equals("public", StringComparison.OrdinalIgnoreCase), context);
                Assert.False(client.StartsWith("mvk1_", StringComparison.OrdinalIgnoreCase), context);
            }

            foreach (var layer in layers)
            {
                Assert.NotEmpty(layer.Access);
                Assert.All(layer.Access, a =>
                    Assert.True(a.Value != LayerRights.None, $"{layer.Name}: {a.Key} {context}")
                );
                Assert.All(layer.Access.Keys, who =>
                    Assert.True(who == "public" || snapshot.Clients.Contains(who), $"{layer.Name}: {who} {context}")
                );
                Assert.True(
                    layer.RightsOf(null) == LayerRights.None || text.Contains("public", StringComparison.Ordinal),
                    $"{layer.Name} became public although the text says nowhere that it is. {context}"
                );
            }
        }

        // The test is only worth something if it reaches both sides, and the new keys on both.
        Assert.InRange(invalid, 500, Documents - 50);
        Assert.True(withClients > 50, $"only {withClients} valid documents with clients");
        Assert.True(aboutAccess > 300, $"only {aboutAccess} errors about clients or access");
        Assert.True(positions.Count > 80, $"only {positions.Count} different error positions were reached");
    }

    [Fact]
    public void Text_with_clients_cut_at_every_position_never_throws_and_never_publishes_a_restricted_layer()
    {
        var restricted = 0;
        for (var length = 0; length <= Text.Length; length++)
        {
            var result = ConfigurationDocument.Parse(Text[..length]);

            Assert.Equal(result.IsValid, result.Errors.IsEmpty);
            if (result.IsValid && Text[..length].Contains("clients:", StringComparison.Ordinal))
            {
                restricted += result.Document.Layers.Length;
                Assert.All(result.Document.Layers, l => Assert.Equal(LayerRights.None, l.RightsOf(null)));
            }
        }

        Assert.True(restricted > 0, "no cut of the text was a valid document with clients and layers");
    }
}
