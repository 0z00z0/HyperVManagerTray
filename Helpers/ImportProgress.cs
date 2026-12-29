namespace HyperVManagerTray.Helpers;

/// <summary>Works out an import's progress while its files are copied, and what is shown after the copy. Pure, so it is testable.</summary>
public static class ImportProgressRules
{
    public const string CertificatesStep = "Adding certificates.";
    public const string DefineStep       = "Defining the VM in Hyper-V.";
    public const string DisksStep        = "Connecting the disks.";
    public const string FinishStep       = "Finishing the VM.";

    private static readonly string[] DiskExtensions = [".vhd", ".vhdx", ".avhd", ".avhdx"];

    /// <summary>A file to copy: each virtual disk file gets its own row, every other file counts as configuration.</summary>
    public static VmFile Describe(string path, long size) =>
        new(DiskExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ? VmFileKind.Disk : VmFileKind.Configuration,
            path, path, size);

    /// <summary>Exact progress: the bytes copied of each file, in the order of <paramref name="files"/>.</summary>
    public static ExportProgress FromCopied(IReadOnlyList<VmFile> files, IReadOnlyList<long> copied)
    {
        long[] done  = [.. files.Select((f, i) => Math.Clamp(copied[i], 0, f.Size ?? 0))];
        long   total = ExportProgressRules.Sum(files);
        return new ExportProgress(ExportProgressRules.Percent(done.Sum(), total), done.Sum(), total,
            ExportProgressRules.Rows(files, done, [.. files.Select((f, i) => done[i] >= (f.Size ?? 0))]), Estimated: false);
    }

    /// <summary>The figures of the copy so far, if any, with the step now under way.</summary>
    public static ExportProgress WithStep(ExportProgress? copied, string step) =>
        copied is null ? new ExportProgress(0, 0, 0, [], Estimated: false, step) : copied with { Step = step };
}
