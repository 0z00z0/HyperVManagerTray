using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>Which disks may be compacted.</summary>
public sealed class DiskCompactRulesTests
{
    private static string? Refusal(string state = "Off", int format = DiskDetails.Vhdx, int type = DiskDetails.Dynamic,
        string? runningVm = null, bool isParent = false, bool attached = false) =>
        DiskCompactRules.Refusal("Machine", state, new DiskDetails(@"C:\a.vhdx", format, type, null, 1), runningVm, isParent, attached);

    [Theory]
    [InlineData("Off", DiskDetails.Dynamic)]
    [InlineData("Saved", DiskDetails.Differencing)]
    public void A_vhdx_that_grows_is_compacted_while_the_vm_is_stopped(string state, int type) => Assert.Null(Refusal(state, type: type));

    [Theory]
    [InlineData("Running")]
    [InlineData("Paused")]
    [InlineData("Unknown")]
    public void A_vm_that_is_not_stopped_is_refused(string state) => Assert.Contains("not stopped", Refusal(state));

    [Fact]
    public void A_disk_that_a_running_vm_uses_is_refused() =>
        Assert.Contains("Other", Refusal(type: DiskDetails.Differencing, runningVm: "Other"));

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(0)]
    public void Another_format_is_refused(int format) => Assert.Contains("Only a VHDX", Refusal(format: format));

    [Fact]
    public void A_disk_that_cannot_shrink_or_be_read_is_refused()
    {
        Assert.Contains("fixed size", Refusal(type: DiskDetails.Fixed));
        Assert.Contains("unknown", Refusal(type: 0));
        Assert.Contains("could not be read", DiskCompactRules.Refusal("Machine", "Off", null, null, false, false));
    }

    [Fact]
    public void A_parent_or_attached_disk_is_refused()
    {
        Assert.Contains("depends on this one", Refusal(isParent: true));
        Assert.Contains("attached", Refusal(attached: true));
    }

    // Without the read-only attachment Hyper-V refuses or silently does less.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void The_documented_modes_are_attached(int mode, bool attached) =>
        Assert.Equal(attached, DiskCompactRules.NeedsAttach((CompactMode)mode));
}
