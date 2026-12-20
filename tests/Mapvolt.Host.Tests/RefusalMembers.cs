using System.Reflection;
using Mapvolt.Core;

namespace Mapvolt.Host.Tests;

/// <summary>
/// The members of <see cref="ServerState"/> and the constructor of <see cref="ObservedSources"/> that refuse the maps of
/// a source that does not answer. They are found by reflection, so that the tests build before the members exist and
/// fail with a clear text instead. As soon as <see cref="ServerState"/> has a member of the same name, the compiler
/// takes that member and not the method here, so the tests need no change. The delegates are made once, so that a
/// call through them allocates nothing.
/// </summary>
internal static class RefusalMembers
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Lazy<Func<ServerState, string, bool>> _isRefused = new(() =>
        Method<Func<ServerState, string, bool>>("IsRefused", "bool IsRefused(string source)")
    );
    private static readonly Lazy<Action<ServerState, string>> _sourceSilent = new(() =>
        Method<Action<ServerState, string>>("SourceSilent", "void SourceSilent(string source)")
    );
    private static readonly Lazy<Action<ServerState, string>> _sourceAnswered = new(() =>
        Method<Action<ServerState, string>>("SourceAnswered", "void SourceAnswered(string source)")
    );
    private static readonly Lazy<Func<ServerState, string, bool>> _refuse = new(() =>
        Method<Func<ServerState, string, bool>>("Refuse", "bool Refuse(string source)")
    );
    private static readonly Lazy<Func<ServerState, CancellationToken, Task>> _untilDoubt = new(() =>
        Method<Func<ServerState, CancellationToken, Task>>(
            "UntilDoubtAsync",
            "Task UntilDoubtAsync(CancellationToken ct)"
        )
    );
    private static readonly Lazy<ConstructorInfo> _observed = new(() =>
    {
        var constructor = typeof(ObservedSources).GetConstructor(
            Any,
            [typeof(IVectorSources), typeof(ServerState), typeof(TimeSpan?), typeof(TimeProvider)]
        );
        Assert.True(
            constructor is not null,
            "ObservedSources needs the constructor of the contract: (IVectorSources inner, ServerState state, "
                + "TimeSpan? patience = null, TimeProvider? time = null)."
        );
        return constructor;
    });

    /// <summary>True while the maps of this source are refused at once.</summary>
    public static bool IsRefused(this ServerState state, string source) => _isRefused.Value(state, source);

    /// <summary>A doubt: a read or an inspection of this source ended without an answer.</summary>
    public static void SourceSilent(this ServerState state, string source) => _sourceSilent.Value(state, source);

    /// <summary>This source answered.</summary>
    public static void SourceAnswered(this ServerState state, string source) => _sourceAnswered.Value(state, source);

    /// <summary>A question failed. False: an answer came since the question began, so the source is not refused.</summary>
    public static bool Refuse(this ServerState state, string source) => _refuse.Value(state, source);

    /// <summary>Ends at the next doubt.</summary>
    public static Task UntilDoubtAsync(this ServerState state, CancellationToken ct) => _untilDoubt.Value(state, ct);

    /// <param name="patience">How long a read may wait for its first chunk before its cancellation is a doubt.</param>
    public static ObservedSources Observe(
        IVectorSources inner,
        ServerState state,
        TimeSpan? patience,
        TimeProvider? time
    ) => (ObservedSources)_observed.Value.Invoke([inner, state, patience, time]);

    private static T Method<T>(string name, string signature)
        where T : Delegate
    {
        var parameters = typeof(T).GetMethod("Invoke")!.GetParameters().Skip(1).Select(p => p.ParameterType).ToArray();
        var method = typeof(ServerState).GetMethod(name, Any, parameters);
        Assert.True(method is not null, $"ServerState needs the member of the contract: {signature}.");
        return (T)Delegate.CreateDelegate(typeof(T), method);
    }
}
