using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>What the progress of an export claims about each disk and the whole.</summary>
public sealed class ExportProgressTests
{
    private const long GB = 1L << 30;

    private static VmFile Disk(string name, long? size, string? group = null) =>
        new(VmFileKind.Disk, $@"X:\disks\{group ?? name}", $@"X:\disks\{name}", size);

    private static VmFile Configuration(long size) => new(VmFileKind.Configuration, "", @"X:\vm\id.vmcx", size);

    private static readonly VmFile[] Two = [Disk("a.vhdx", 40 * GB), Disk("b.vhdx", 60 * GB)];

    [Fact]
    public void Sizes_give_each_disk_and_the_total()
    {
        var progress = ExportProgressRules.FromSizes(Two, [40 * GB, 15 * GB]);

        Assert.Equal((55, 55 * GB, 100 * GB, false), (progress.Percent, progress.Done, progress.Total, progress.Estimated));
        Assert.Equal([("a.vhdx", 100, "Done"), ("b.vhdx", 25, "25%")], progress.Rows.Select(r => (r.Label, r.Percent, r.StateText)));
    }

    [Fact]
    public void A_file_that_is_missing_or_larger_than_its_source_stays_within_bounds()
    {
        var progress = ExportProgressRules.FromSizes(Two, [41 * GB, null]);

        Assert.Equal(40, progress.Percent);
        Assert.Equal([40 * GB, 0L], progress.Rows.Select(r => r.Done));
        Assert.Equal("0%", progress.Rows[1].StateText);
    }

    [Fact]
    public void A_disk_short_of_its_last_byte_is_not_done()
    {
        var row = ExportProgressRules.FromSizes(Two, [40 * GB - 1, null]).Rows[0];

        Assert.Equal((99, "99%"), (row.Percent, row.StateText));
    }

    [Fact]
    public void Configuration_written_at_another_size_counts_as_done()
    {
        var progress = ExportProgressRules.FromSizes([Disk("a.vhdx", GB), Configuration(2000)], [0, 1200]);

        Assert.Equal(("Configuration files", "Done"), (progress.Rows[^1].Label, progress.Rows[^1].StateText));
    }

    [Theory]
    [InlineData(55, true)]
    [InlineData(58, true)]
    [InlineData(59, false)]
    [InlineData(52, true)]
    [InlineData(51, false)]
    public void Sizes_are_believed_only_near_the_percentage_reported(int percent, bool agrees) =>
        Assert.Equal(agrees, ExportProgressRules.Agrees(Two, [40 * GB, 15 * GB], percent));

    [Fact]
    public void The_percentage_fills_the_disks_in_the_order_they_appeared()
    {
        var progress = ExportProgressRules.FromPercent(Two, [1, 0], 70);

        Assert.True(progress.Estimated);
        Assert.Equal(70 * GB, progress.Done);
        Assert.Equal([10 * GB, 60 * GB], progress.Rows.Select(r => r.Done));
        Assert.Equal(["25%", "Done"], progress.Rows.Select(r => r.StateText));
    }

    [Fact]
    public void An_estimate_calls_the_newest_disk_done_only_at_the_end()
    {
        Assert.Equal("99%", ExportProgressRules.FromPercent(Two, [0], 60).Rows[0].StateText);
        Assert.All(ExportProgressRules.FromPercent(Two, [0, 1], 100).Rows, r => Assert.True(r.Finished));
    }

    [Fact]
    public void Only_the_total_is_shown_when_no_disk_can_be_seen_or_sized()
    {
        var unseen  = ExportProgressRules.FromPercent(Two, [], 30);
        var unsized = ExportProgressRules.FromPercent(ExportProgressRules.Followed([Two[0], Disk("b.vhdx", null)]), [], 30);

        Assert.Empty(unseen.Rows);
        Assert.Equal((30, 30 * GB, 100 * GB), (unseen.Percent, unseen.Done, unseen.Total));
        Assert.Empty(unsized.Rows);
        Assert.Equal("30%", unsized.Text);
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(5, "1 more disk")]
    [InlineData(7, "3 more disks")]
    public void Disks_past_the_fourth_share_a_row(int count, string? last)
    {
        VmFile[] disks = [.. Enumerable.Range(1, count).Select(n => Disk($"{n}.vhdx", n * GB))];

        var rows = ExportProgressRules.FromSizes(disks, [.. disks.Select(_ => (long?)0)]).Rows;

        Assert.Equal(last is null ? 4 : 5, rows.Count);
        if (last is null) return;
        Assert.Equal(last, rows[4].Label);
        Assert.Equal(disks.Skip(4).Sum(d => d.Size), rows[4].Size);
    }

    [Fact]
    public void A_disk_and_its_checkpoint_files_share_a_row()
    {
        var row = Assert.Single(ExportProgressRules.FromSizes(
            [Disk("a.vhdx", 3 * GB), Disk("a_1.avhdx", GB, group: "a.vhdx")], [3 * GB, null]).Rows);

        Assert.Equal(("a.vhdx", 75), (row.Label, row.Percent));
    }

    [Theory]
    [InlineData(1, "1 second")]
    [InlineData(45, "45 seconds")]
    [InlineData(61, "1 minute 1 second")]
    [InlineData(3599, "59 minutes 59 seconds")]
    [InlineData(90000, "25 hours 0 minutes")]
    public void Elapsed_time_is_written_in_whole_words(int seconds, string text) =>
        Assert.Equal(text, ExportProgressRules.ElapsedText(TimeSpan.FromSeconds(seconds)));

    // ── Reading the export folder ────────────────────────────────────────────────

    [Fact]
    public void Files_growing_with_the_percentage_are_shown_as_read()
    {
        var last = Follow([(0, 0), (50, 500), (50, 500)]);

        Assert.False(last.Estimated);
        Assert.Equal(("a.vhdx", 500L), (Assert.Single(last.Rows).Label, last.Rows[0].Done));
    }

    [Fact]
    public void A_file_at_full_length_from_the_start_is_never_shown_as_done_early()
    {
        // At 98% the size alone would agree with the percentage again.
        var last = Follow([(10, 1000), (10, 1000), (98, 1000), (98, 1000)]);

        Assert.True(last.Estimated);
        Assert.Equal("98%", Assert.Single(last.Rows).StateText);
    }

    [Fact]
    public void A_folder_that_cannot_be_read_leaves_the_total()
    {
        var shown = new Shown();
        using var progress = new ExportFolderProgress([Disk("a.vhdx", 1000)],
            Path.Combine(Path.GetTempPath(), $"hvt-missing-{Guid.NewGuid():N}"), shown);

        for (int i = 0; i < 2; i++) { progress.Report(40); progress.Dispose(); }

        Assert.Empty(shown.Last!.Rows);
        Assert.Equal((40, 400L), (shown.Last.Percent, shown.Last.Done));
    }

    [Fact]
    public void A_copy_counts_the_bytes_of_each_file_separately()
    {
        var folder = Directory.CreateTempSubdirectory("hvt-progress-");
        try
        {
            string At(string name) => Path.Combine(folder.FullName, name);
            File.WriteAllBytes(At("a"), new byte[300]);
            File.WriteAllBytes(At("b"), new byte[200]);
            var reports = new List<long[]>();

            FolderCopy.CopyFiles([(At("a"), At("a2")), (At("b"), At("b2"))], copied => reports.Add([.. copied]), default);

            Assert.Equal([[0L, 0L], [300L, 0L], [300L, 200L]], reports);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Reports each percentage with the disk's copy at that length. A report shows what the one before it read.</summary>
    private static ExportProgress Follow((int Percent, int Length)[] steps)
    {
        var folder = Directory.CreateTempSubdirectory("hvt-progress-");
        try
        {
            var disks = folder.CreateSubdirectory("Virtual Hard Disks");
            var shown = new Shown();
            using var progress = new ExportFolderProgress([Disk("a.vhdx", 1000)], folder.FullName, shown);
            foreach (var (percent, length) in steps)
            {
                File.WriteAllBytes(Path.Combine(disks.FullName, "a.vhdx"), new byte[length]);
                progress.Report(percent);
                progress.Dispose();   // waits for the read
            }
            return shown.Last!;
        }
        finally { folder.Delete(recursive: true); }
    }

    private sealed class Shown : IProgress<ExportProgress>
    {
        public ExportProgress? Last { get; private set; }
        public void Report(ExportProgress value) => Last = value;
    }
}
