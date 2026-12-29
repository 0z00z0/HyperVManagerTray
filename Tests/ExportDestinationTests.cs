using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>Which folders an export may be written to. What Windows would say is handed in, so no drive is read.</summary>
public sealed class ExportDestinationTests
{
    private const int NvmeBus = 17, UsbBus = 7, VirtualBus = 15;

    private static string? Refusal(string path, DriveType drive = DriveType.Fixed, DriveType volume = DriveType.Fixed, int? bus = NvmeBus) =>
        ExportDestination.Refusal(ExportDestination.Normalise(path), _ => drive, _ => (volume, bus));

    [Theory]
    [InlineData(NvmeBus)]
    [InlineData(UsbBus)]
    public void A_fixed_physical_disk_is_accepted(int bus)
    {
        Assert.Null(Refusal(@"C:\Exports", bus: bus));
        Assert.True(ExportDestination.IsFullPath(@"C:\Exports"));
    }

    [Theory]
    [InlineData(DriveType.Network, "mapped network drive")]
    [InlineData(DriveType.NoRootDirectory, "mapped network drive")]
    [InlineData(DriveType.Removable, "removable")]
    [InlineData(DriveType.Ram, "RAM")]
    [InlineData(DriveType.CDRom, "not a fixed disk")]
    [InlineData(DriveType.Unknown, "not a fixed disk")]
    public void A_drive_that_is_not_fixed_is_refused_with_its_reason(DriveType type, string reason)
    {
        Assert.Contains(reason, Refusal(@"X:\Exports", drive: type));
        Assert.Contains(reason, Refusal(@"C:\Mounted\Exports", volume: type));
    }

    [Fact]
    public void A_virtual_disk_is_refused() => Assert.Contains("virtual disk", Refusal(@"V:\Exports", bus: VirtualBus));

    [Fact]
    public void A_disk_that_could_not_be_read_is_refused() => Assert.Contains("did not say", Refusal(@"C:\Exports", bus: null));

    [Fact]
    public void A_drive_that_is_refused_is_not_looked_into()
    {
        var asked = false;

        ExportDestination.Refusal(@"X:\Exports", _ => DriveType.Network, _ => { asked = true; return (DriveType.Fixed, NvmeBus); });

        Assert.False(asked);
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\server\share\Exports")]
    [InlineData("//server/share/Exports")]
    [InlineData("\"\\\\server\\share\\My exports\"")]
    public void A_share_is_accepted_and_lists_what_it_needs(string typed)
    {
        Assert.Null(Refusal(typed, drive: DriveType.Unknown, bus: null));
        Assert.True(ExportDestination.IsFullPath(ExportDestination.Normalise(typed)));

        var needs = ExportDestination.Prerequisites(ExportDestination.Normalise(typed), "EXAMPLE-PC");
        Assert.Contains(needs, line => line.Contains("EXAMPLE-PC$"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Exports")]
    [InlineData("C:")]
    [InlineData("C:Exports")]
    [InlineData(@"\Exports")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData(@"\\?\C:\Exports")]
    [InlineData(@"\\.\C:\Exports")]
    public void Anything_else_is_refused(string typed)
    {
        Assert.NotNull(Refusal(typed));
        Assert.False(ExportDestination.IsFullPath(ExportDestination.Normalise(typed)));
        Assert.Empty(ExportDestination.Prerequisites(ExportDestination.Normalise(typed), "EXAMPLE-PC"));
    }

    [Fact]
    public void A_local_disk_lists_no_needs() => Assert.Empty(ExportDestination.Prerequisites(@"C:\Exports", "EXAMPLE-PC"));
}
