using System.Text.Json;

namespace Mapvolt.Host.Tests;

/// <summary>Section 8: the settings that divide the memory of the container live in the runtime configuration of the program.</summary>
public sealed class RuntimeConfigTests
{
    private static JsonElement Settings()
    {
        var file = Path.Combine(
            Path.GetDirectoryName(typeof(MapvoltHost).Assembly.Location)!,
            "mapvolt.runtimeconfig.json"
        );
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        return document.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties").Clone();
    }

    [Fact]
    public void The_managed_heap_may_use_40_percent_of_the_container()
    {
        Assert.Equal(40, Settings().GetProperty("System.GC.HeapHardLimitPercent").GetInt32());
    }

    [Fact]
    public void The_collector_is_the_workstation_one_without_a_background_thread()
    {
        // The web SDK would turn Server GC on if the project did not say otherwise.
        Assert.False(Settings().GetProperty("System.GC.Server").GetBoolean());
        Assert.False(Settings().GetProperty("System.GC.Concurrent").GetBoolean());
    }

    [Fact]
    public void Numbers_and_dates_do_not_depend_on_a_culture_so_the_image_needs_no_ICU()
    {
        Assert.True(Settings().GetProperty("System.Globalization.Invariant").GetBoolean());
    }
}
