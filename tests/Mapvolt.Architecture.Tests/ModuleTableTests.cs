using System.Text.Json;
using System.Xml.Linq;

namespace Mapvolt.Architecture.Tests;

/// <summary>Criterion 1: a reference that the module table forbids makes <c>dotnet test</c> fail.</summary>
[Trait("Criterion", "1")]
public sealed class ModuleTableTests
{
    public static TheoryData<string> Modules => ModuleTable.Names;

    public static TheoryData<string> ModulesWithoutDatabase =>
        ModuleTable.NamesExcept("Mapvolt.Sources.PostGis", "Mapvolt.Host");

    [Fact]
    public void Every_module_has_a_row_in_the_table()
    {
        var folders = Directory
            .EnumerateFiles(Path.Combine(Repository.Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(file => Path.GetFileNameWithoutExtension(file))
            .Order(StringComparer.Ordinal);

        Assert.Equal(ModuleTable.Rows.Select(row => row.Name).Order(StringComparer.Ordinal), folders);
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void A_project_file_names_only_allowed_modules(string module)
    {
        var references = Repository
            .Includes(Repository.Project(module), "ProjectReference")
            .Select(path => Path.GetFileNameWithoutExtension(path.Replace('\\', '/')));

        AssertNothingForbidden(module, "project", references.Except(ModuleTable.Row(module).Modules));
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void A_project_file_names_only_allowed_packages(string module)
    {
        var packages = Repository.Includes(Repository.Project(module), "PackageReference");

        AssertNothingForbidden(module, "package", packages.Except(AllowedPackages(module)));
    }

    /// <summary>The lock file also shows what reached a module through an imported file.</summary>
    [Theory]
    [MemberData(nameof(Modules))]
    public void A_lock_file_holds_only_allowed_direct_packages(string module)
    {
        using var file = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Repository.Root, "src", module, "packages.lock.json"))
        );
        var direct = file
            .RootElement.GetProperty("dependencies")
            .EnumerateObject()
            .SelectMany(framework => framework.Value.EnumerateObject())
            .Where(package => package.Value.GetProperty("type").GetString() == "Direct")
            .Select(package => package.Name)
            .Distinct();

        AssertNothingForbidden(module, "package", direct.Except(AllowedPackages(module)));
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Only_protocols_and_host_use_the_web_framework(string module)
    {
        var project = Repository.Project(module);
        var frameworks = Repository.Includes(project, "FrameworkReference").ToList();
        if ((string?)project.Root!.Attribute("Sdk") == "Microsoft.NET.Sdk.Web")
        {
            frameworks.Add("Microsoft.AspNetCore.App");
        }
        string[] allowed = ModuleTable.Row(module).AspNetCore ? ["Microsoft.AspNetCore.App"] : [];

        AssertNothingForbidden(module, "framework", frameworks.Except(allowed));
    }

    /// <summary>A path to a file, or an import, would go around the lists above.</summary>
    [Theory]
    [MemberData(nameof(Modules))]
    public void A_project_file_has_no_reference_to_a_file_and_no_import(string module)
    {
        var project = Repository.Project(module);
        var hidden = project
            .Descendants()
            .Where(element => element.Name.LocalName is "Reference" or "Import" or "Sdk")
            .Select(element => element.ToString(SaveOptions.DisableFormatting));

        AssertNothingForbidden(module, "file", hidden);
    }

    [Fact]
    public void Shared_build_files_add_no_reference_to_the_modules()
    {
        string[] items =
        [
            "ProjectReference",
            "PackageReference",
            "FrameworkReference",
            "Reference",
            "GlobalPackageReference",
        ];
        var shared = Directory
            .EnumerateFiles(Repository.Root)
            .Concat(Repository.BuildFiles("src"))
            .Where(file => Path.GetExtension(file) is ".props" or ".targets");

        var found =
            from file in shared
            let content = XDocument.Load(file)
            from item in items
            from name in Repository.Includes(content, item)
            select $"{Path.GetRelativePath(Repository.Root, file)}: {item} {name}";

        Assert.Empty(found);
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void A_compiled_module_uses_only_what_the_table_allows(string module)
    {
        var row = ModuleTable.Row(module);

        var forbidden = CompiledModule
            .Read(row.AssemblyName)
            .References.Where(name =>
                !CompiledModule.IsBaseLibrary(name)
                && !row.Modules.Contains(name)
                && !row.Packages.Contains(name)
                && !(row.AspNetCore && CompiledModule.IsAspNetCore(name))
            );

        AssertNothingForbidden(module, "assembly", forbidden);
    }

    /// <summary>The table keeps SQL out of the protocols. ADO.NET is in the base library, so it needs its own check.</summary>
    [Theory]
    [MemberData(nameof(ModulesWithoutDatabase))]
    public void Only_the_source_and_the_host_use_the_database_interfaces(string module)
    {
        Assert.DoesNotContain(
            "System.Data.Common",
            CompiledModule.Read(ModuleTable.Row(module).AssemblyName).References
        );
    }

    private static string[] AllowedPackages(string module) =>
        [.. ModuleTable.Row(module).Packages, ModuleTable.Hashing];

    private static void AssertNothingForbidden(string module, string kind, IEnumerable<string> forbidden)
    {
        var names = forbidden.ToArray();
        Assert.True(
            names.Length == 0,
            $"{module} must not use this {kind}: {string.Join(", ", names)}. See the table Modules in CLAUDE.md."
        );
    }
}
