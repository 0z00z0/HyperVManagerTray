using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

public sealed class VmSummaryUiTests
{
    private const long Gigabyte = 1L << 30;

    private static readonly VmSummary Nothing = new("id", "Off", 0, 0, false, 0, 0, 0, null, 0, 0, [], null);

    [Fact]
    public void What_hyper_v_did_not_say_is_left_out() =>
        Assert.Equal([SummaryIcon.State], VmSummaryUi.Items(Nothing, 0, 0).Select(i => i.Icon));

    [Fact]
    public void A_disk_that_could_not_be_read_has_a_dash_and_no_meter()
    {
        var disk = VmSummaryUi.Items(Nothing with { Disks = 2, DiskCapacity = Gigabyte }, 8, Gigabyte)[1];

        Assert.Equal("2 · –", disk.Value);
        Assert.Null(disk.Fraction);
    }

    [Theory]
    [InlineData(false, 1024, 16384, "")]
    [InlineData(true, 1024, 16384, "1–16 GB")]
    [InlineData(true, 512, 16384, "512 MB–16 GB")]
    [InlineData(true, 1024, 1048576, "1 GB–no limit")]   // what Hyper-V stores when no maximum was set
    public void Dynamic_memory_shows_its_limits(bool dynamic, long minimum, long maximum, string note)
    {
        var memory = VmSummaryUi.Items(Nothing with
        {
            MemoryBytes = 8 * Gigabyte, DynamicMemory = dynamic, MinimumMemory = minimum << 20, MaximumMemory = maximum << 20,
        }, 8, 32 * Gigabyte)[1];

        Assert.Equal("8 GB", memory.Value);
        Assert.Equal(note, memory.Note);
        Assert.Equal(dynamic, memory.Tooltip.Contains("Maximum"));
    }

    [Fact]
    public void Meters_compare_with_the_whole()
    {
        var vm = Nothing with { Processors = 4, MemoryBytes = 32 * Gigabyte, Disks = 1, DiskBytes = Gigabyte, DiskCapacity = 4 * Gigabyte };

        Assert.Equal([null, 0.25, 1, 0.25], VmSummaryUi.Items(vm, 16, 16 * Gigabyte).Select(i => i.Fraction));
    }
}
