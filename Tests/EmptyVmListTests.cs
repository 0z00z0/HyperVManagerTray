using HyperVManagerTray.Helpers;
using HyperVManagerTray.Models;
using Xunit;
using static HyperVManagerTray.Helpers.VmTransferRules;

namespace HyperVManagerTray.Tests;

/// <summary>What the empty "VMs on this PC" list says, by the state of VM management.</summary>
public sealed class EmptyVmListTests
{
    [Theory]
    [InlineData(HyperVServiceState.Stopped,  EmptyList.ServiceStopped,  "VM management is stopped.")]
    [InlineData(HyperVServiceState.Starting, EmptyList.ServiceStarting, "VM management is starting…")]
    [InlineData(HyperVServiceState.Stopping, EmptyList.ServiceStopping, "VM management is stopping.")]
    public void A_service_that_is_not_running_is_named_even_when_the_host_reads_as_readable(
        HyperVServiceState vmms, EmptyList expected, string text)
    {
        Assert.Equal(expected, EmptyListState(enabled: true, readable: true, vms: 0, vmms));
        Assert.Equal(expected, EmptyListState(enabled: true, readable: false, vms: 0, vmms));
        Assert.Equal(text, EmptyListText(expected));
    }

    [Theory]
    [InlineData(HyperVServiceState.Running)]
    [InlineData(HyperVServiceState.Unknown)]
    [InlineData(HyperVServiceState.NotInstalled)]
    public void A_running_or_unread_service_leaves_the_plain_empty_text(HyperVServiceState vmms)
    {
        Assert.Equal(EmptyList.NoVms, EmptyListState(true, true, 0, vmms));
        Assert.Equal("There are no VMs on this PC.", EmptyListText(EmptyList.NoVms));
        Assert.Equal(EmptyList.NotAnswering, EmptyListState(true, false, 0, vmms));
    }

    [Fact]
    public void Hyper_V_being_off_wins_over_the_service_and_VMs_win_over_everything()
    {
        Assert.Equal(EmptyList.HyperVOff, EmptyListState(false, false, 0, HyperVServiceState.Stopped));
        Assert.Equal(EmptyList.None, EmptyListState(true, true, 1, HyperVServiceState.Stopped));
        Assert.Null(EmptyListText(EmptyList.None));
    }
}
