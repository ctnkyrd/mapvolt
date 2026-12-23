using System.Reflection;
using Mapvolt.Config;
using Mapvolt.Core;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The two members of the host for a stored revision that the tests call directly. They are found by reflection, so that
/// the tests build before the members exist and fail with a clear text instead.
/// </summary>
internal static class StartMembers
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>The loader of a stored revision: its number is the last parameter, after the ones of today.</summary>
    public static SnapshotLoader StoredLoader(long revision, params object?[] arguments)
    {
        var made = typeof(SnapshotLoader).GetConstructors().Single();
        Assert.True(
            made.GetParameters()[^1] is { Name: "revision" } last && last.ParameterType == typeof(long),
            "SnapshotLoader needs the parameter of the contract, as the last one: long revision."
        );
        return (SnapshotLoader)made.Invoke([.. arguments, revision]);
    }

    /// <summary>One pool for each source of the document, opened by <paramref name="open"/>.</summary>
    /// <param name="stored">True: a source without a usable connection is a source that is down. False: it refuses the start.</param>
    public static IVectorSources CreateSources(
        ConfigurationDocument document,
        bool stored,
        string label,
        Func<SourceDefinition, IVectorSources> open
    )
    {
        var create = typeof(SnapshotLoader)
            .Assembly.GetType("Mapvolt.Host.SourceSet")
            ?.GetMethod("Create", Any, [typeof(ConfigurationDocument), typeof(bool), typeof(string), open.GetType()]);
        Assert.True(
            create is not null,
            "SourceSet needs the member: static SourceSet Create(ConfigurationDocument document, bool stored, string "
                + "label, Func<SourceDefinition, IVectorSources> open)."
        );
        return (IVectorSources)
            create.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [document, stored, label, open], null)!;
    }
}
