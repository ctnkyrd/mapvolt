using System.Collections;
using System.Reflection;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The members of <see cref="ServerState"/> for layers whose table no longer fits their facts. They are found by
/// reflection, so that the tests build before the members exist and fail with a clear text instead. As soon as
/// <see cref="ServerState"/> has a member of the same name, the compiler takes that member and not the method here.
/// </summary>
internal static class StaleMembers
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Lazy<Action<ServerState, string>> _layerStale = new(() =>
    {
        var method = typeof(ServerState).GetMethod("LayerStale", Any, [typeof(string)]);
        Assert.True(method is not null, "ServerState needs the member of the contract: void LayerStale(string layer).");
        return method.CreateDelegate<Action<ServerState, string>>();
    });

    private static readonly Lazy<MethodInfo> _takeStaleLayers = new(() =>
    {
        var method = typeof(ServerState).GetMethod("TakeStaleLayers", Any, Type.EmptyTypes);
        Assert.True(
            method is not null && typeof(IEnumerable<string>).IsAssignableFrom(method.ReturnType),
            "ServerState needs the member of the contract: a list of names TakeStaleLayers(), such as string[]."
        );
        return method;
    });

    /// <summary>A read found that the table of this layer no longer fits its facts. Wakes the loop.</summary>
    public static void LayerStale(this ServerState state, string layer) => _layerStale.Value(state, layer);

    /// <summary>The names given since the last call, in the order of their first arrival, each once.</summary>
    public static string[] TakeStaleLayers(this ServerState state) =>
        [.. ((IEnumerable)_takeStaleLayers.Value.Invoke(state, null)!).Cast<string>()];
}
