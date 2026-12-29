namespace HyperVManagerTray.Helpers;

/// <summary>One line of an export's progress: a disk, the disks past the last row, or the configuration.</summary>
public sealed record ExportRow(string Label, long Done, long Size, bool Finished)
{
    // A full bar is kept for a file known to be finished.
    public int Percent => Finished ? 100 : Math.Min(99, ExportProgressRules.Percent(Done, Size));

    public string SizeText => Finished ? VmStorageRules.SizeText(Size) : ExportProgressRules.OfText(Done, Size);

    public string StateText => Finished ? "Done" : $"{Percent}%";
}

/// <summary>How far an export or an import has come.</summary>
/// <param name="Total">Zero when the size of a disk could not be read, or when nothing is copied.</param>
/// <param name="Rows">Empty when only the total is known.</param>
/// <param name="Estimated">The rows are worked out from the total rather than read from the files.</param>
/// <param name="Step">What an import does besides copying; null otherwise.</param>
public sealed record ExportProgress(int Percent, long Done, long Total, IReadOnlyList<ExportRow> Rows, bool Estimated,
    string? Step = null)
{
    public string Text => Total > 0 ? $"{ExportProgressRules.OfText(Done, Total)}, {Percent}%" : $"{Percent}%";

    public IReadOnlyList<string> Lines(TimeSpan elapsed)
    {
        List<string> lines = [];
        if (Step is not null) lines.Add(Step);
        if (Step is null || Total > 0) lines.Add($"Total: {Text}");
        lines.Add($"Elapsed: {ExportProgressRules.ElapsedText(elapsed)}");
        return lines;
    }
}

/// <summary>Works out an export's progress per disk and in total. Pure, so it is testable.</summary>
public static class ExportProgressRules
{
    public const int MaxDisks = 4;

    // Percentage points between Hyper-V's own figure and the file sizes before the sizes are not believed.
    private const int Tolerance = 3;

    public const string EstimatedText = "The figures for each disk are estimates.";

    public static int Percent(long done, long size) => size <= 0 ? 0 : (int)(Math.Clamp(done, 0, size) * 100 / size);

    public static string OfText(long done, long size) => $"{VmStorageRules.SizeText(done)} of {VmStorageRules.SizeText(size)}";

    /// <summary>The files to follow, or none when the size of a disk is unknown.</summary>
    public static IReadOnlyList<VmFile> Followed(IReadOnlyList<VmFile> files) =>
        files.Any(f => IsDisk(f) && f.Size is null) ? [] : [.. files.Where(f => f.Size is not null)];

    /// <summary>Whether the sizes found fit the percentage Hyper-V reports. A copy may give a file its full length
    /// before its contents, and then they do not.</summary>
    /// <param name="found">The size of each file at the destination, in the order of <paramref name="files"/>; null when missing.</param>
    public static bool Agrees(IReadOnlyList<VmFile> files, IReadOnlyList<long?> found, int percent) =>
        Math.Abs(Percent(files.Select((f, i) => Written(f, found[i])).Sum(), Sum(files)) - percent) <= Tolerance;

    /// <summary>Progress as the sizes found say it.</summary>
    public static ExportProgress FromSizes(IReadOnlyList<VmFile> files, IReadOnlyList<long?> found)
    {
        var done = files.Select((f, i) => Written(f, found[i])).ToArray();
        return new ExportProgress(Percent(done.Sum(), Sum(files)), done.Sum(), Sum(files),
            Rows(files, done, [.. files.Select((f, i) => found[i] is not null && done[i] == f.Size)]), Estimated: false);
    }

    /// <summary>Progress from Hyper-V's percentage alone: its share of the bytes fills the disks in the order their files appeared.</summary>
    /// <param name="appeared">Indexes in <paramref name="files"/> of the files seen at the destination, first seen first.</param>
    public static ExportProgress FromPercent(IReadOnlyList<VmFile> files, IReadOnlyList<int> appeared, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        long total = Sum(files), done = total / 100 * percent + total % 100 * percent / 100;
        var disks = appeared.Where(i => IsDisk(files[i])).ToList();
        if (disks.Count == 0) return new ExportProgress(percent, done, total, [], Estimated: false);

        var written  = new long[files.Count];
        var finished = new bool[files.Count];
        foreach (var i in appeared.Except(disks)) (written[i], finished[i]) = (files[i].Size ?? 0, true);
        long left = Math.Max(0, done - written.Sum());
        foreach (var i in disks)
        {
            written[i]  = Math.Min(left, files[i].Size ?? 0);
            left       -= written[i];
            // The newest file may still be written to, whatever the percentage says.
            finished[i] = written[i] == files[i].Size && (i != disks[^1] || percent == 100);
        }
        return new ExportProgress(percent, done, total, Rows(files, written, finished), Estimated: true);
    }

    /// <summary>At most <see cref="MaxDisks"/> disks, then one row for the others and one for the configuration.</summary>
    internal static List<ExportRow> Rows(IReadOnlyList<VmFile> files, long[] done, bool[] finished)
    {
        var all   = Enumerable.Range(0, files.Count).ToList();
        var disks = all.Where(i => IsDisk(files[i])).GroupBy(i => files[i].Group, StringComparer.OrdinalIgnoreCase).ToList();
        var rows  = disks.Take(MaxDisks).Select(d => Row(Path.GetFileName(d.Key), [.. d])).ToList();
        int more  = disks.Count - rows.Count;
        if (more > 0) rows.Add(Row(more == 1 ? "1 more disk" : $"{more} more disks", [.. disks.Skip(MaxDisks).SelectMany(d => d)]));
        if (all.Where(i => !IsDisk(files[i])).ToList() is { Count: > 0 } other) rows.Add(Row("Configuration files", other));
        return rows;

        ExportRow Row(string label, List<int> of) =>
            new(label, of.Sum(i => done[i]), of.Sum(i => files[i].Size ?? 0), of.All(i => finished[i]));
    }

    public static string ElapsedText(TimeSpan elapsed)
    {
        static string Count(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
        return elapsed.TotalHours >= 1 ? $"{Count((int)elapsed.TotalHours, "hour")} {Count(elapsed.Minutes, "minute")}"
            : elapsed.TotalMinutes >= 1 ? $"{Count(elapsed.Minutes, "minute")} {Count(elapsed.Seconds, "second")}"
            : Count(elapsed.Seconds, "second");
    }

    internal static bool IsDisk(VmFile file) => file.Kind is VmFileKind.Disk or VmFileKind.ParentDisk;

    internal static long Sum(IReadOnlyList<VmFile> files) => files.Sum(f => f.Size ?? 0);

    // Hyper-V writes the small configuration files anew, so their size differs from the original.
    private static long Written(VmFile file, long? found) =>
        found is null ? 0 : IsDisk(file) ? Math.Clamp(found.Value, 0, file.Size ?? 0) : file.Size ?? 0;
}
