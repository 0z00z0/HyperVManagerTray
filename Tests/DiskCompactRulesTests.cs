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

    [Theory]
    [InlineData(unchecked((int)0x80310000), "BitLocker locked")]
    [InlineData(1005, "Unknown format")]
    [InlineData(21, "Read error 21")]
    public void A_volume_that_cannot_be_read_names_the_reason(int error, string text) =>
        Assert.Equal(text, UsedSpace.OfFailedRead(error).Text);

    [Fact]
    public void One_unread_volume_replaces_the_sum_with_its_reason()
    {
        var read = new UsedSpace(UsedSpaceState.Measured, 5);
        Assert.Equal(new UsedSpace(UsedSpaceState.Measured, 10), UsedSpace.OfDisk([read, read]));
        Assert.Equal(UsedSpaceState.Locked, UsedSpace.OfDisk([read, new(UsedSpaceState.NoVolume), new(UsedSpaceState.Locked)]).State);
        Assert.Equal(UsedSpaceState.NoVolume, UsedSpace.OfDisk([]).State);
    }

    [Theory]
    [InlineData(UsedSpaceState.Locked, 0, true)]
    [InlineData(UsedSpaceState.UnknownFileSystem, 1, false)]
    [InlineData(UsedSpaceState.UnknownFileSystem, 3, true)]
    [InlineData(UsedSpaceState.NoVolume, 9, false)]
    [InlineData(UsedSpaceState.NoVolume, 10, true)]
    [InlineData(UsedSpaceState.NotFound, 10, true)]
    public void Measuring_ends_in_bounded_time(UsedSpaceState state, int seconds, bool final) =>
        Assert.Equal(final, new UsedSpace(state).IsFinal(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData("{E3C9E316-0B5C-4DB8-817D-F92DF00215AE}", null, true)]
    [InlineData(null, 0x0F, true)]
    [InlineData(null, 0x07, false)]
    [InlineData("{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", null, false)]
    public void Only_partitions_without_files_are_skipped(string? gptType, int? mbrType, bool skipped) =>
        Assert.Equal(skipped, UsedSpace.HoldsNoFiles(gptType, mbrType));

    private static CompactRun Run(long? before, long? after, int seconds = 12, string? failure = null, string path = "a") =>
        new(path, CompactMode.Pretrimmed, TimeSpan.FromSeconds(seconds), before, after, failure);

    [Fact]
    public void A_run_shows_its_method_duration_sizes_difference_and_result()
    {
        const long gb = 1L << 30;
        string Size(long n) => VmStorageRules.SizeText(n * gb);
        Assert.Equal($"Already trimmed · 12 s · {Size(5)} to {Size(3)} · {Size(2)} smaller · Done", Run(5 * gb, 3 * gb).Text);
        Assert.Contains($"1 min 5 s · {Size(3)} to {Size(5)} · {Size(2)} larger", Run(3 * gb, 5 * gb, 65).Text);
        Assert.EndsWith("no change · Cancelled", Run(gb, gb, failure: "Cancelled").Text);
        Assert.Contains("1 h 2 min", Run(gb, gb, 3720).Text);
        Assert.Contains("difference unknown", Run(gb, null).Text);
    }

    [Fact]
    public void The_last_five_runs_on_the_disk_are_shown_newest_first()
    {
        var runs = Enumerable.Range(1, 7).Select(n => Run(n, n)).Append(Run(8, 8, path: "b"));
        Assert.Equal([7, 6, 5, 4, 3], CompactRun.Recent(runs, "A").Select(r => r.Before!.Value));
    }

    [Fact]
    public void Unknown_used_space_stops_compacting_only_while_the_disk_is_attached()
    {
        Assert.False(DiskCompactRules.StopsCompacting("The file is in use."));
        Assert.True(DiskCompactRules.StopsCompacting("It failed. " + DiskCompactRules.StillAttached));
    }
}
