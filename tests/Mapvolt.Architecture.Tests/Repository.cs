using System.Reflection;
using System.Xml.Linq;

namespace Mapvolt.Architecture.Tests;

/// <summary>The files of the repository as they lie on disk.</summary>
internal static class Repository
{
    public static string Root { get; } =
        Path.GetFullPath(
            typeof(Repository)
                .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(attribute => attribute.Key == "RepositoryRoot")
                .Value!
        );

    public static XDocument Project(string module) =>
        XDocument.Load(Path.Combine(Root, "src", module, module + ".csproj"));

    /// <summary>Project files and the files MSBuild imports by itself, without build output.</summary>
    public static IEnumerable<string> BuildFiles(string folder) =>
        new[] { "*.csproj", "*.props", "*.targets" }
            .SelectMany(pattern =>
                Directory.EnumerateFiles(Path.Combine(Root, folder), pattern, SearchOption.AllDirectories)
            )
            .Where(file => !IsOutput(file));

    public static IEnumerable<string> Includes(XDocument project, string item) =>
        project
            .Descendants()
            .Where(element => element.Name.LocalName == item)
            .Select(element => (string?)element.Attribute("Include") ?? (string?)element.Attribute("Update") ?? "")
            .SelectMany(value =>
                value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            );

    private static bool IsOutput(string file) =>
        Path.GetRelativePath(Root, file)
            .Split(Path.DirectorySeparatorChar)
            .Any(part => part is "bin" or "obj" or "artifacts");
}
