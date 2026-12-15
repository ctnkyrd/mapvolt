using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Mapvolt.Architecture.Tests;

/// <summary>
/// A branch of the application builder answers before the access step runs, so the Host never makes one. Routes are
/// endpoints and pass the step; Task.Run is no branch.
/// </summary>
public sealed class BranchRuleTests
{
    private static readonly string[] Branches =
    [
        "Microsoft.AspNetCore.Builder.MapExtensions.Map",
        "Microsoft.AspNetCore.Builder.MapWhenExtensions.MapWhen",
        "Microsoft.AspNetCore.Builder.UseWhenExtensions.UseWhen",
        "Microsoft.AspNetCore.Builder.RunExtensions.Run",
    ];

    [Fact]
    public void The_host_makes_no_branch_of_the_application_builder()
    {
        var file = Path.Combine(AppContext.BaseDirectory, ModuleTable.Row("Mapvolt.Host").AssemblyName + ".dll");
        using var stream = File.OpenRead(file);

        Assert.Empty(BranchesIn(stream));
    }

    /// <summary>Shows that the check sees each branch and nothing else.</summary>
    [Fact]
    public void The_check_finds_the_four_branches_but_no_route_and_no_Task_Run()
    {
        using var self = File.OpenRead(typeof(Sample).Assembly.Location);

        Assert.Equal(Branches.Order(StringComparer.Ordinal), BranchesIn(self).Order(StringComparer.Ordinal));
    }

    private static string[] BranchesIn(Stream assembly)
    {
        using var image = new PEReader(assembly);
        var metadata = image.GetMetadataReader();
        return
        [
            .. metadata
                .MemberReferences.Select(handle => metadata.GetMemberReference(handle))
                .Where(member => member.Parent.Kind == HandleKind.TypeReference)
                .Select(member =>
                {
                    var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
                    return $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}.{metadata.GetString(member.Name)}";
                })
                .Distinct()
                .Where(name => Branches.Contains(name)),
        ];
    }

    private static class Sample
    {
        public static void Use(IApplicationBuilder app)
        {
            app.Map("/a", b => b.Run(_ => Task.CompletedTask));
            app.MapWhen(_ => true, _ => { });
            app.UseWhen(_ => true, _ => { });
            _ = Task.Run(() => { });
        }

        public static void Route(WebApplication app) => app.Map("/b", (RequestDelegate)(_ => Task.CompletedTask));
    }
}
