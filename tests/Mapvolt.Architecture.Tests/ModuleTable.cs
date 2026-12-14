namespace Mapvolt.Architecture.Tests;

/// <summary>What a module may use. One entry is one row of the table "Modules" in CLAUDE.md.</summary>
/// <param name="Name">Folder and project name under <c>src</c>.</param>
/// <param name="Modules">Modules it may reference.</param>
/// <param name="Packages">Packages it may reference. Everything else is forbidden, not only the names in the table.</param>
/// <param name="AspNetCore">Whether it may use the ASP.NET Core framework.</param>
public sealed record ModuleRow(string Name, string[] Modules, string[] Packages, bool AspNetCore = false)
{
    /// <summary>File name of the compiled module, without the extension.</summary>
    public string AssemblyName => Name == "Mapvolt.Host" ? "mapvolt" : Name;

    public override string ToString() => Name;
}

public static class ModuleTable
{
    private const string Core = "Mapvolt.Core";
    private const string Engine = "Mapvolt.Engine";

    /// <summary>Counts as part of the base library (CLAUDE.md), so every module may use it.</summary>
    public const string Hashing = "System.IO.Hashing";

    /// <summary>The modules that may be compiled with pointers.</summary>
    public static readonly string[] MayUsePointers = [Engine, "Mapvolt.Render"];

    public static readonly ModuleRow[] Rows =
    [
        new(Core, [], []),
        new(Engine, [Core], []),
        new("Mapvolt.Sources.PostGis", [Core], ["Npgsql"]),
        // PROJ comes with package 7. Its package is added here by that change.
        new("Mapvolt.Projection", [Core], []),
        new("Mapvolt.Render", [Core], ["SkiaSharp", "SkiaSharp.NativeAssets.Linux.NoDependencies"]),
        new("Mapvolt.Overviews", [Core], []),
        new("Mapvolt.Config", [Core], ["YamlDotNet"]),
        new("Mapvolt.Protocols.Wms", [Core, Engine], [], AspNetCore: true),
        new("Mapvolt.Protocols.Wfs", [Core, Engine], [], AspNetCore: true),
        new(
            "Mapvolt.Host",
            [
                Core,
                Engine,
                "Mapvolt.Sources.PostGis",
                "Mapvolt.Projection",
                "Mapvolt.Render",
                "Mapvolt.Overviews",
                "Mapvolt.Config",
                "Mapvolt.Protocols.Wms",
                "Mapvolt.Protocols.Wfs",
            ],
            ["Npgsql", "SkiaSharp", "SkiaSharp.NativeAssets.Linux.NoDependencies", "YamlDotNet"],
            AspNetCore: true
        ),
    ];

    public static TheoryData<string> Names => [.. Rows.Select(row => row.Name)];

    public static TheoryData<string> NamesExcept(params string[] modules) =>
        [.. Rows.Select(row => row.Name).Except(modules)];

    public static ModuleRow Row(string name) => Rows.Single(row => row.Name == name);
}
