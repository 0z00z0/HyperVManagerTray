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

    [Fact]
    public void Meters_compare_with_the_whole()
    {
        var vm = Nothing with { Processors = 4, MemoryBytes = 32 * Gigabyte, Disks = 1, DiskBytes = Gigabyte, DiskCapacity = 4 * Gigabyte };

        Assert.Equal([null, 0.25, 1, 0.25], VmSummaryUi.Items(vm, 16, 16 * Gigabyte).Select(i => i.Fraction));
    }
}
