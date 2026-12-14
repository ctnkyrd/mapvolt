using System.Xml.Linq;

namespace Mapvolt.Architecture.Tests;

/// <summary>Criterion 1, the rules for code that a machine can check.</summary>
[Trait("Criterion", "1")]
public sealed class CodeRuleTests
{
    /// <summary>
    /// Static fields that may change, as "Namespace.Type.field", each with a comment that says why.
    /// The list starts empty. A new entry is a decision of the reviewer, not of the author.
    /// </summary>
    private static readonly string[] JustifiedStaticState = [];

    public static TheoryData<string> Modules => ModuleTable.Names;

    public static TheoryData<string> ModulesWithoutPointers => ModuleTable.NamesExcept(ModuleTable.MayUsePointers);

    [Theory]
    [MemberData(nameof(Modules))]
    public void A_module_has_no_static_mutable_state(string module)
    {
        var found = CompiledModule
            .Read(ModuleTable.Row(module).AssemblyName)
            .MutableStaticFields.Except(JustifiedStaticState)
            .ToArray();

        Assert.True(
            found.Length == 0,
            $"{module} has static fields that are neither readonly nor const: {string.Join(", ", found)}."
        );
    }

    [Fact]
    public void Only_engine_and_render_allow_pointers_in_their_project_files()
    {
        var found = Directory
            .EnumerateFiles(Repository.Root)
            .Where(file => Path.GetExtension(file) is ".props" or ".targets")
            .Concat(Repository.BuildFiles("src"))
            .Concat(Repository.BuildFiles("tests"))
            .Where(file =>
                XDocument
                    .Load(file)
                    .Descendants()
                    .Any(element =>
                        element.Name.LocalName == "AllowUnsafeBlocks"
                        && !string.Equals(element.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                    )
            )
            .Select(file => Path.GetFileNameWithoutExtension(file));

        Assert.Empty(found.Except(ModuleTable.MayUsePointers));
    }

    /// <summary>The compiler marks a module that was built with pointers allowed, wherever the setting came from.</summary>
    [Theory]
    [MemberData(nameof(ModulesWithoutPointers))]
    public void Only_engine_and_render_are_compiled_with_pointers_allowed(string module)
    {
        Assert.False(CompiledModule.Read(ModuleTable.Row(module).AssemblyName).HasUnverifiableCode);
    }

    /// <summary>Shows that the check for static fields sees what it should and nothing else.</summary>
    [Fact]
    public void The_check_for_static_state_finds_fields_and_properties_but_no_constants_and_lambdas()
    {
        using var self = File.OpenRead(typeof(Sample).Assembly.Location);

        var found = CompiledModule
            .Read(self)
            .MutableStaticFields.Where(name => name.Contains("+Sample", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(2, found.Length);
        Assert.Contains(found, name => name.EndsWith(".s_field", StringComparison.Ordinal));
        Assert.Contains(found, name => name.Contains("<Property>", StringComparison.Ordinal));
    }

    private static class Sample
    {
        public const int Constant = 1;
        public static readonly int Fixed = 2;

        [ThreadStatic]
        private static int s_field;

        public static int Property { get; set; }
        public static int ReadOnlyProperty { get; } = 3;

        public static Func<int, int> Lambda() => x => x + Constant + Fixed + ReadOnlyProperty;

        public static int Use() => ++s_field + ++Property;
    }
}
