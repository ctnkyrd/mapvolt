using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Mapvolt.Architecture.Tests;

/// <summary>Facts from the metadata of a compiled module. The module is read, not loaded.</summary>
internal sealed class CompiledModule
{
    private static readonly HashSet<string> BaseLibrary = AssembliesIn(
        Path.GetDirectoryName(typeof(object).Assembly.Location)!
    );

    public required string[] References { get; init; }
    public required string[] MutableStaticFields { get; init; }
    public required bool HasUnverifiableCode { get; init; }

    public static bool IsBaseLibrary(string assembly) =>
        assembly == ModuleTable.Hashing || BaseLibrary.Contains(assembly);

    /// <summary>The assemblies of the ASP.NET Core framework that belongs to the running .NET version.</summary>
    public static bool IsAspNetCore(string assembly) =>
        !IsBaseLibrary(assembly)
        && (
            assembly.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
            || assembly.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)
            || assembly == "Microsoft.Net.Http.Headers"
        );

    public static CompiledModule Read(string assemblyName)
    {
        var file = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
        Assert.True(File.Exists(file), $"The compiled module {assemblyName}.dll is not in the output of the tests.");
        using var stream = File.OpenRead(file);
        return Read(stream);
    }

    public static CompiledModule Read(Stream assembly)
    {
        using var image = new PEReader(assembly);
        var metadata = image.GetMetadataReader();
        return new CompiledModule
        {
            References =
            [
                .. metadata.AssemblyReferences.Select(handle =>
                    metadata.GetString(metadata.GetAssemblyReference(handle).Name)
                ),
            ],
            MutableStaticFields = [.. MutableStatics(metadata).Order(StringComparer.Ordinal)],
            HasUnverifiableCode = metadata
                .GetCustomAttributes(EntityHandle.ModuleDefinition)
                .Any(handle => AttributeName(metadata, handle) == "UnverifiableCodeAttribute"),
        };
    }

    private static IEnumerable<string> MutableStatics(MetadataReader metadata)
    {
        foreach (var handle in metadata.FieldDefinitions)
        {
            var field = metadata.GetFieldDefinition(handle);
            var isStatic = (field.Attributes & FieldAttributes.Static) != 0;
            var isFixed = (field.Attributes & (FieldAttributes.InitOnly | FieldAttributes.Literal)) != 0;
            if (!isStatic || isFixed)
            {
                continue;
            }
            var type = FullName(metadata, field.GetDeclaringType());
            if (!IsCompilerCache(type))
            {
                yield return type + "." + metadata.GetString(field.Name);
            }
        }
    }

    // The compiler keeps delegates of lambdas and method groups in types called <>c, <>O and so on. They are
    // written once with a value that never differs. The field behind a static property with a setter lies in
    // the type itself and is NOT covered here: that is mutable state like any other.
    private static bool IsCompilerCache(string type) =>
        type.Split('+').Any(part => part.StartsWith("<>", StringComparison.Ordinal))
        || type.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal);

    private static string FullName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(type.Name);
        if (!type.GetDeclaringType().IsNil)
        {
            return FullName(metadata, type.GetDeclaringType()) + "+" + name;
        }
        var space = metadata.GetString(type.Namespace);
        return space.Length == 0 ? name : space + "." + name;
    }

    private static string AttributeName(MetadataReader metadata, CustomAttributeHandle handle)
    {
        var constructor = metadata.GetCustomAttribute(handle).Constructor;
        if (constructor.Kind != HandleKind.MemberReference)
        {
            return "";
        }
        var parent = metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        return parent.Kind == HandleKind.TypeReference
            ? metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)parent).Name)
            : "";
    }

    private static HashSet<string> AssembliesIn(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*.dll").Select(file => Path.GetFileNameWithoutExtension(file))];
}
