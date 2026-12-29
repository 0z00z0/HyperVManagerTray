using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>What the progress of an import claims about each file copied and about the steps after it.</summary>
public sealed class ImportProgressTests
{
    private static readonly VmFile[] Files =
    [
        ImportProgressRules.Describe(@"X:\e\Virtual Hard Disks\a.vhdx", 1000),
        ImportProgressRules.Describe(@"X:\e\Virtual Hard Disks\b.VHDX", 3000),
        ImportProgressRules.Describe(@"X:\e\Virtual Machines\id.vmcx", 10),
    ];

    [Theory]
    [InlineData("a.vhdx", VmFileKind.Disk)]
    [InlineData("a.VHD", VmFileKind.Disk)]
    [InlineData("a_1.avhdx", VmFileKind.Disk)]
    [InlineData("id.vmcx", VmFileKind.Configuration)]
    [InlineData("id.vmrs", VmFileKind.Configuration)]
    public void Each_virtual_disk_file_is_a_disk_and_every_other_file_is_configuration(string name, VmFileKind kind) =>
        Assert.Equal(kind, ImportProgressRules.Describe($@"X:\{name}", 1).Kind);

    [Fact]
    public void Copied_bytes_give_exact_figures_per_disk_and_in_total()
    {
        var progress = ImportProgressRules.FromCopied(Files, [1000, 1500, 0]);

        Assert.Equal((2500, 4010, 62, false), (progress.Done, progress.Total, progress.Percent, progress.Estimated));
        Assert.Equal([("a.vhdx", 100, "Done"), ("b.VHDX", 50, "50%"), ("Configuration files", 0, "0%")],
            progress.Rows.Select(r => (r.Label, r.Percent, r.StateText)));
    }

    [Fact]
    public void A_file_is_done_only_when_its_last_byte_is_copied()
    {
        var rows = ImportProgressRules.FromCopied(Files, [999, 3000, 10]).Rows;

        Assert.Equal(["99%", "Done", "Done"], rows.Select(r => r.StateText));
    }

    [Fact]
    public void Everything_copied_reads_one_hundred_percent()
    {
        var progress = ImportProgressRules.FromCopied(Files, [1000, 3000, 10]);

        Assert.Equal((100, progress.Total), (progress.Percent, progress.Done));
        Assert.All(progress.Rows, r => Assert.Equal("Done", r.StateText));
    }

    [Fact]
    public void A_step_after_the_copy_keeps_the_figures_of_the_copy()
    {
        var copied   = ImportProgressRules.FromCopied(Files, [1000, 3000, 10]);
        var progress = ImportProgressRules.WithStep(copied, ImportProgressRules.FinishStep);

        Assert.Equal(("Finishing the VM.", copied.Rows, 100), (progress.Step, progress.Rows, progress.Percent));
    }

    [Fact]
    public void A_step_without_a_copy_has_no_rows_and_no_total()
    {
        var progress = ImportProgressRules.WithStep(null, ImportProgressRules.DefineStep);

        Assert.Empty(progress.Rows);
        Assert.Equal(["Defining the VM in Hyper-V.", "Elapsed: 5 seconds"], progress.Lines(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Lines_show_the_step_first_then_the_total_and_the_time()
    {
        var copied = ImportProgressRules.FromCopied(Files, [1000, 3000, 10]);

        var plain = copied.Lines(TimeSpan.FromSeconds(62));
        var step  = ImportProgressRules.WithStep(copied, ImportProgressRules.DisksStep).Lines(TimeSpan.FromSeconds(62));

        Assert.Equal(["Total: ", "Elapsed: 1 minute 2 seconds"], [plain[0][..7], plain[1]]);
        Assert.Equal(["Connecting the disks.", plain[0], plain[1]], step);
    }
}
