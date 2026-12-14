using System.Collections.Frozen;
using System.Reflection;
using Mapvolt.Core;

namespace Mapvolt.Config.Tests;

/// <summary>
/// The rights of a layer in <c>Core</c>: what everybody has, plus what this client has. The expected values are the
/// contract in words, not the output of the code. <c>Core</c> has no test project of its own.
/// </summary>
[Trait("Package", "Access")]
public sealed class LayerRightsTests
{
    private static readonly LayerDefinition _lakes = SilentSourceWorld
        .Parse(SilentSourceWorld.Head + SilentSourceWorld.Layer("lakes"))
        .Layers[0];

    /// <summary>Entries as in a document, "public: map, planning: all", put into the map in this order.</summary>
    public static FrozenDictionary<string, LayerRights> Access(string entries) =>
        entries
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split(": "))
            .ToFrozenDictionary(
                e => e[0],
                e => Enum.Parse<LayerRights>(e[1], ignoreCase: true),
                StringComparer.Ordinal
            );

    [Theory]
    // No entries: nobody.
    [InlineData("", null, LayerRights.None)]
    [InlineData("", "planning", LayerRights.None)]
    [InlineData("", "public", LayerRights.None)]
    // Only the public.
    [InlineData("public: map", null, LayerRights.Map)]
    [InlineData("public: features", null, LayerRights.Features)]
    [InlineData("public: all", null, LayerRights.All)]
    [InlineData("public: map", "planning", LayerRights.Map)]
    // Only a client.
    [InlineData("planning: all", null, LayerRights.None)]
    [InlineData("planning: all", "planning", LayerRights.All)]
    [InlineData("planning: all", "surveyors", LayerRights.None)]
    [InlineData("planning: all, surveyors: map", "surveyors", LayerRights.Map)]
    // Both: a client has what the public has, plus its own. It never has less than somebody without a key.
    [InlineData("public: map, planning: features", "planning", LayerRights.All)]
    [InlineData("public: map, planning: all", "planning", LayerRights.All)]
    [InlineData("public: all, planning: map", "planning", LayerRights.All)]
    [InlineData("public: map, planning: map", "planning", LayerRights.Map)]
    [InlineData("public: map, planning: features", null, LayerRights.Map)]
    [InlineData("public: map, planning: features", "surveyors", LayerRights.Map)]
    // The reserved word as the name of a client gives nothing but what everybody has.
    [InlineData("public: map, planning: all", "public", LayerRights.Map)]
    [InlineData("public: map, planning: all", "PUBLIC", LayerRights.Map)]
    [InlineData("planning: all", "Public", LayerRights.None)]
    // An entry in other letters is not the public. Part A4 refuses the name; here it must not open the layer.
    [InlineData("Public: all", null, LayerRights.None)]
    [InlineData("PUBLIC: all", "planning", LayerRights.None)]
    [InlineData("PUBLİC: all, publıc: all", null, LayerRights.None)]
    // Names are compared letter by letter.
    [InlineData("planning: all", "Planning", LayerRights.None)]
    [InlineData("planning: all", "planning ", LayerRights.None)]
    [InlineData("planning: all", "", LayerRights.None)]
    [InlineData("imar: all", "ımar", LayerRights.None)]
    [InlineData("imar: all", "İMAR", LayerRights.None)]
    [InlineData("kıyı: map", "kıyı", LayerRights.Map)]
    public void A_client_has_what_the_public_has_plus_its_own(string access, string? client, LayerRights expected) =>
        Assert.Equal(expected, (_lakes with { Access = Access(access) }).RightsOf(client));

    /// <summary>Section 9: a required value, no null that means public, and nothing that opens a layer by default.</summary>
    [Fact]
    public void Code_that_forgets_the_access_of_a_layer_does_not_compile()
    {
        var constructor = Assert.Single(typeof(LayerDefinition).GetConstructors());
        var last = constructor.GetParameters()[^1];

        Assert.Equal("Access", last.Name);
        Assert.Equal(typeof(FrozenDictionary<string, LayerRights>), last.ParameterType);
        Assert.False(last.HasDefaultValue);
        Assert.Equal(NullabilityState.NotNull, new NullabilityInfoContext().Create(last).ReadState);
    }

    [Fact]
    public void The_rights_are_flags_and_the_reserved_word_is_public()
    {
        Assert.Equal(typeof(byte), Enum.GetUnderlyingType(typeof(LayerRights)));
        Assert.Equal(["None", "Map", "Features", "All"], Enum.GetNames<LayerRights>());
        Assert.Equal([0, 1, 2, 3], Enum.GetValues<LayerRights>().Select(r => (int)r));
        Assert.Equal("public", LayerDefinition.Public);
    }

    /// <summary>
    /// Asked by name, so that this test fails and not the build. What an answer does with the two kinds belongs to the
    /// parts A2 and C: until then nobody throws them.
    /// </summary>
    [Fact]
    public void Core_has_the_two_kinds_of_refusal_and_the_mark_of_a_route()
    {
        Assert.Contains("Unauthenticated", Enum.GetNames<ErrorKind>());
        Assert.Contains("Forbidden", Enum.GetNames<ErrorKind>());

        var mark = typeof(LayerDefinition).Assembly.GetType("Mapvolt.Core.AsksRights");
        Assert.NotNull(mark);
        Assert.True(mark is { IsPublic: true, IsSealed: true, IsClass: true });
        Assert.NotNull(mark.GetConstructor(Type.EmptyTypes));
    }
}
