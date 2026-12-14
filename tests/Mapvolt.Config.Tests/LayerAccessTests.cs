using System.Collections.Frozen;
using System.Reflection;
using Mapvolt.Core;
using static Mapvolt.Config.Tests.ActiveDocument;
using static Mapvolt.Config.Tests.LayerRightsTests;
using static Mapvolt.Config.Tests.RunningUnavailable;
using static Mapvolt.Config.Tests.SilentSourceWorld;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The access of a layer in the configuration. No document can say it yet, so the reader writes <c>public: all</c>, and
/// the tests that need another value change the model. The part that brings the key <c>access</c> replaces
/// <see cref="With"/> by text.
/// </summary>
[Trait("Package", "Access")]
public sealed class LayerAccessTests
{
    private static readonly string Text = Head + Layer("lakes") + Layer("rivers");

    /// <summary>The document with another access of the layer "lakes", as the reader would return it.</summary>
    private static ConfigurationDocument With(string text, FrozenDictionary<string, LayerRights> access)
    {
        var model = Parse(text).Model;
        model = model with
        {
            Layers =
            [
                .. model.Layers.Select(l =>
                    l.Definition.Name == "lakes" ? l with { Definition = l.Definition with { Access = access } } : l
                ),
            ],
        };
        var constructor = Assert.Single(
            typeof(ConfigurationDocument).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
        );
        return (ConfigurationDocument)constructor.Invoke([model, Canonical.Hash(Canonical.Document(model)), text]);
    }

    private static ValueTask<CompileResult> Compile(
        ConfigurationDocument document,
        SilentSourceWorld world,
        RunningConfiguration? running
    ) =>
        SnapshotCompiler.CompileAsync(
            document,
            2,
            world,
            new FakeProjection(),
            TestContext.Current.CancellationToken,
            running
        );

    private static async Task<RunningConfiguration> RunningOn(ConfigurationDocument document)
    {
        var result = await Compile(document, new SilentSourceWorld { Answer = _ => Facts(RowsBefore) }, null);
        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        return new RunningConfiguration(document, result.Snapshot);
    }

    private static void IsPublic(LayerDefinition layer)
    {
        Assert.Equal([KeyValuePair.Create("public", LayerRights.All)], layer.Access);
        Assert.False(layer.Access.ContainsKey("PUBLIC"), "the names of clients must be compared letter by letter");
    }

    // ---- what the reader writes ----

    [Fact]
    public async Task Without_clients_every_layer_is_public_and_no_client_is_known()
    {
        var example = await SnapshotCompiler.CompileAsync(
            Parse(Example.Text),
            1,
            new FakeSources(FakeSource.ForExample()),
            new FakeProjection(),
            TestContext.Current.CancellationToken
        );
        var active = await World(("lakes", "down")).CompileActive(Text + Layer("fields", "land"), known: null);

        Assert.True(example.IsValid, string.Join("\n", example.Errors));
        Assert.NotEmpty(example.Snapshot.InOrder);
        Assert.All(example.Snapshot.InOrder, l => IsPublic(l.Definition));
        Assert.Empty(example.Snapshot.Clients);

        // A layer that cannot be drawn now is as public as before.
        Assert.Contains(active.Snapshot.Unavailable, l => l.Definition.Name == "lakes");
        Assert.All(active.Snapshot.Unavailable, l => IsPublic(l.Definition));
        Assert.All(active.Snapshot.InOrder, l => IsPublic(l.Definition));
        Assert.Empty(active.Snapshot.Clients);
    }

    /// <summary>Until the last part nobody can write a restriction, so nobody can believe in one that does not work.</summary>
    [Theory]
    [InlineData("clients", "clients: { planning: {} }\n", "")]
    [InlineData("clients", "clients: {}\n", "")]
    [InlineData("layers.lakes.access", "", "    access: { public: all }\n")]
    [InlineData("layers.lakes.access", "", "    access:\n")]
    public void The_keys_clients_and_access_are_unknown(string path, string top, string body)
    {
        var result = ConfigurationDocument.Parse(top + Head + Layer("lakes", body: body));

        var error = Assert.Single(result.Errors);
        Assert.Equal(path, error.Path);
        Assert.Contains("unknown key", error.Message);
    }

    // ---- the canonical text ----

    [Fact]
    public void The_canonical_text_tells_any_two_accesses_apart_and_does_not_know_their_order()
    {
        string[] rights = ["", "map", "features", "all"];
        var all = (
            from a in rights
            from b in rights
            from c in rights
            select new[] { $"public: {a}", $"planning: {b}", $"imar: {c}" }.Where(e => !e.EndsWith(": ")).ToArray()
        ).ToList();
        var otherOrder = 0;

        var texts = all.Select(entries =>
            {
                var one = Access(string.Join(", ", entries));
                var other = Access(string.Join(", ", entries.Reverse()));
                otherOrder += one.Keys.SequenceEqual(other.Keys) ? 0 : 1;
                Assert.Equal(With(Text, one).Digest, With(Text, other).Digest);
                return With(Text, one).Digest;
            })
            .ToList();

        Assert.Equal(64, texts.Distinct().Count());
        Assert.True(otherOrder > 0, "the two maps never had another order, so this test shows nothing");
    }

    // ---- the comparison of two documents ----

    public static TheoryData<string, string> Changes =>
        new()
        {
            { "public: all", "" }, // open to all, open to nobody
            { "public: all", "public: map" },
            { "public: map", "public: features" },
            { "public: map", "planning: map" },
            { "planning: all", "surveyors: all" },
            { "planning: all", "Planning: all" },
            { "public: map, planning: all", "public: map" },
            { "public: map, planning: all", "public: map, planning: features" },
            { "public: map, planning: all", "public: all, planning: map" },
        };

    [Theory]
    [MemberData(nameof(Changes))]
    public void Another_access_is_a_change_that_the_operator_can_read(string one, string other)
    {
        foreach (var (before, after) in new[] { (one, other), (other, one) })
        {
            var (a, b) = (With(Text, Access(before)), With(Text, Access(after)));

            var changes = DocumentComparison.Compare(a, b);

            Assert.NotEqual(a.Digest, b.Digest);
            Assert.NotEmpty(changes);
            Assert.All(changes, c =>
            {
                Assert.Equal((ChangeKind.Changed, "lakes"), (c.Kind, c.Subject));
                Assert.StartsWith("layers.lakes.access.", c.Path + "."); // one line, or one for each client
                Assert.NotEqual(c.Before, c.After);
            });
            var unchanged = DocumentComparison.UnchangedLayers(a, b);
            Assert.Equal(1, unchanged);
            Assert.DoesNotContain("cannot say how", DocumentComparison.Describe(changes, unchanged));
        }
    }

    [Fact]
    public void Two_maps_with_the_same_content_are_no_change()
    {
        var one = With(Text, Access("public: map, planning: all, imar: features"));
        var other = With(Text, Access("imar: features, planning: all, public: map"));

        Assert.NotSame(one.Layers[0].Access, other.Layers[0].Access);
        Assert.Equal(one.Digest, other.Digest);
        Assert.Empty(DocumentComparison.Compare(one, other));
        Assert.Equal(2, DocumentComparison.UnchangedLayers(one, other));
    }

    // ---- a source that does not answer ----

    /// <summary>
    /// A right must be removable while the database is down. The snapshot has the new access, or the old right would
    /// stay although the server says that the document is active.
    /// </summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Another_access_alone_is_accepted_while_the_source_is_silent(string before, string after)
    {
        var running = await RunningOn(With(Text, Access(before)));
        var next = With(Text, Access(after));
        Assert.NotEqual(running.Document.Digest, next.Digest);

        foreach (var kind in new[] { ErrorKind.SourceUnavailable, ErrorKind.Busy })
        {
            var result = await Compile(next, Without(kind, "city"), running);

            Assert.True(result.IsValid, string.Join("\n", result.Errors));
            Assert.Equal(["city"], result.SilentSources);
            var lakes = result.Snapshot.Layers["lakes"];
            Assert.Equal(RowsBefore, lakes.Facts.EstimatedRows);
            Assert.Equal(Access(after).OrderBy(e => e.Key), lakes.Definition.Access.OrderBy(e => e.Key));
        }
    }

    [Theory]
    [InlineData("busy", "down")]
    [InlineData("dropped", "dropped")]
    public async Task A_layer_that_is_off_stays_off_with_its_new_access(string before, string now)
    {
        var running = await RunningWith(Text, ("lakes", before));
        var next = With(Text, Access("planning: map"));
        Assert.NotEqual(running.Document.Digest, next.Digest);

        var result = await Compile(next, World(("lakes", now)), running);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        var lakes = Assert.Single(result.Snapshot.Unavailable).Definition;
        Assert.Equal([KeyValuePair.Create("planning", LayerRights.Map)], lakes.Access);
    }

    [Fact]
    public async Task Another_access_does_not_hide_another_table()
    {
        var running = await RunningOn(With(Text, Access("public: all")));
        var next = With(Text.Replace("t.lakes", "t.ponds"), Access("planning: map"));

        var result = await Compile(next, Without(ErrorKind.SourceUnavailable, "city"), running);

        Assert.Equal("layers.lakes", Assert.Single(result.Errors).Path);
    }

    // ---- what earlier versions left on a disk ----

    /// <summary>
    /// From <c>shasum -a 256</c> over the text <c>&lt;build&gt;s4:city;s9:osm.roads;~;i~;s9:EPSG:3857;~;i0;i~;</c>,
    /// written by hand. The code of the tag v0.1.0-alpha.1 gave the same.
    /// </summary>
    private const string BuildDigestOfRoads = "c224c5e36b00078cfa7ed9a3a5eb12ca40dc01f40efd011b97bd367e545739cd";

    private const string Alpha1Document = """
        # Göller, as alpha.1 read it
        version: 1
        sources:
          city: { type: postgis, connection: env:CITY_DB }
        layers:
          roads: { source: city, table: osm.roads }
          parcels:
            title: Göl kıyısı
            source: city
            table: cadastre.parcels
            filter: { class: lake }
            services: [wms]
            styles: { default: { rules: [{ fill: "#112233" }] } }

        """;

    private const string Alpha1Facts = """
        {
          "format": 1,
          "number": 1,
          "created": "2026-12-14T16:16:34Z",
          "author": "qa",
          "parent": null,
          "content_of": null,
          "sha256": "82a9e0fe2d4ae532603bd6c2471302e5e6bb7975fb0cb740d506663835b80cd9"
        }

        """;

    /// <summary>
    /// The files that the code of the tag v0.1.0-alpha.1 wrote, byte for byte. They hold a hash of the document as it was
    /// written and nothing of the canonical text, so a change of that text cannot make them look damaged or changed.
    /// </summary>
    [Fact]
    public void A_revision_that_alpha_1_stored_is_read_as_the_same_document_with_public_layers()
    {
        using var folder = new RevisionFolder();
        folder.Write("active", "1\n");
        folder.Write("revisions/000001.yaml", Alpha1Document);
        folder.Write("revisions/000001.json", Alpha1Facts);
        var content = folder.Content();

        Assert.Equal(new ActiveRevision(1, false), folder.Open().ReadActive());
        var stored = Parse(folder.Read(1).Text);
        Assert.Null(Assert.Single(folder.Open().List()).Error);

        Assert.All(stored.Layers, IsPublic);
        Assert.Empty(DocumentComparison.Compare(stored, Parse(Alpha1Document)));
        Assert.Equal(content, folder.Content());
    }

    /// <summary>The digest that keeps built overviews: a change of rights rebuilds nothing, and neither does this version.</summary>
    [Fact]
    public async Task The_build_digest_knows_no_access_and_is_the_one_of_alpha_1()
    {
        var compiled = await Compile(Parse(Alpha1Document), new SilentSourceWorld(), null);
        Assert.Equal(BuildDigestOfRoads, compiled.Snapshot!.Layers["roads"].BuildDigest);

        foreach (var access in new[] { "", "public: map", "planning: all" })
        {
            var layers = (await Compile(With(Text, Access(access)), new SilentSourceWorld(), null)).Snapshot!.Layers;
            var plain = (await Compile(Parse(Text), new SilentSourceWorld(), null)).Snapshot!.Layers;
            Assert.Equal(plain["lakes"].BuildDigest, layers["lakes"].BuildDigest);
        }
    }
}
