using System.Reflection;
using Mapvolt.Core;
using Mapvolt.Sources.PostGis.Tables;

namespace Mapvolt.Sources.PostGis.Tests;

/// <summary>
/// The members of the table guard that <see cref="TableInfo"/> and <see cref="GeometryType"/> do not have yet. They are
/// found by reflection, so that the tests build before the members exist and fail with a clear text instead. As soon
/// as <see cref="TableInfo"/> has a member <c>Fits</c>, the compiler takes it and not the method here. The delegates
/// are made once, so that a call through them allocates nothing.
/// </summary>
internal static class GuardMembers
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Lazy<Func<TableInfo, LayerFacts, bool>> _fits = new(() =>
        Method<Func<TableInfo, LayerFacts, bool>>(
            typeof(TableInfo),
            "Fits",
            [typeof(LayerFacts)],
            "TableInfo needs the member of the contract: public bool Fits(LayerFacts facts)."
        )
    );

    private static readonly Lazy<Func<int, string>> _crsIdOf = new(() =>
        Method<Func<int, string>>(
            typeof(GeometryType),
            "CrsIdOf",
            [typeof(int)],
            "GeometryType needs the member of the contract: internal static string CrsIdOf(int srid)."
        )
    );

    /// <summary>True if what the source knows of the table agrees with the geometry facts of a query.</summary>
    public static bool Fits(this TableInfo table, LayerFacts facts) => _fits.Value(table, facts);

    /// <summary>The one place that turns an SRID into the id of a CRS.</summary>
    public static string CrsIdOf(int srid) => _crsIdOf.Value(srid);

    private static T Method<T>(Type owner, string name, Type[] parameters, string missing)
        where T : Delegate
    {
        var method = owner.GetMethod(name, Any, parameters);
        var returns = typeof(T).GetMethod("Invoke")!.ReturnType;
        Assert.True(method is not null && method.ReturnType == returns, missing);
        return method.CreateDelegate<T>();
    }
}
