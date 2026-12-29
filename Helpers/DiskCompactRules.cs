namespace HyperVManagerTray.Helpers;

/// <summary>The modes of <c>CompactVirtualHardDisk</c>, by its numbers.</summary>
public enum CompactMode : ushort { Full = 0, Quick = 1, Retrim = 2, Pretrimmed = 3, Prezeroed = 4 }

/// <param name="Refusal">Why the disk cannot be compacted, or null when it can.</param>
public sealed record CompactableDisk(string Path, long? FileSize, long? Capacity, string? Refusal);

/// <summary>One finished run, kept for the dialog's list.</summary>
/// <param name="Failure">Why it did not finish, or null when it did.</param>
public sealed record CompactRun(string Path, CompactMode Mode, TimeSpan Duration, long? Before, long? After, string? Failure)
{
    /// <summary>The method, how long it took, the file size before and after, the difference and the result.</summary>
    public string Text => string.Join(" · ", DiskCompactRules.Modes.First(m => m.Mode == Mode).Label, DurationText,
        $"{VmStorageRules.SizeText(Before)} to {VmStorageRules.SizeText(After)}", Difference, Failure ?? "Done");

    private string DurationText => Duration.TotalMinutes < 1 ? $"{Duration.Seconds} s"
        : Duration.TotalHours < 1 ? $"{Duration.Minutes} min {Duration.Seconds} s"
        : $"{(int)Duration.TotalHours} h {Duration.Minutes} min";

    private string Difference => (Before - After) switch
    {
        null  => "difference unknown",
        0     => "no change",
        > 0   => $"{VmStorageRules.SizeText(Before - After)} smaller",
        _     => $"{VmStorageRules.SizeText(After - Before)} larger",
    };

    /// <summary>The last five runs on a disk, newest first.</summary>
    /// <param name="runs">Oldest first.</param>
    public static IReadOnlyList<CompactRun> Recent(IEnumerable<CompactRun> runs, string path) =>
        [.. runs.Where(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)).Reverse().Take(5)];
}

/// <summary>How a look at a disk's used space ended. When volumes differ, the first of these names the reason.</summary>
public enum UsedSpaceState { Locked, UnknownFileSystem, ReadError, NoVolume, Offline, NotInitialised, NotFound, Measured }

/// <param name="Error">The Windows error code when a volume could not be read.</param>
public sealed record UsedSpace(UsedSpaceState State, long Bytes = 0, int Error = 0)
{
    /// <summary>How long Windows gets to find the volumes of a newly attached disk.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // A new disk can look like this for a moment, but not for long.
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(3);

    private const int UnrecognisedVolume = 1005;                    // ERROR_UNRECOGNIZED_VOLUME
    private const int LockedVolume       = unchecked((int)0x80310000); // FVE_E_LOCKED_VOLUME

    /// <summary>What the dialog shows. Short, because it stands in a narrow column.</summary>
    public string Text => State switch
    {
        UsedSpaceState.Measured          => VmStorageRules.SizeText(Bytes),
        UsedSpaceState.Locked            => "BitLocker locked",
        UsedSpaceState.UnknownFileSystem => "Unknown format",
        UsedSpaceState.ReadError         => $"Read error {Error}",
        UsedSpaceState.NoVolume          => "No Windows volume",
        UsedSpaceState.Offline           => "Disk is offline",
        UsedSpaceState.NotInitialised    => "Not initialised",
        _                                => "Timed out",
    };

    /// <summary>Whether looking again after <paramref name="waited"/> is pointless.</summary>
    public bool IsFinal(TimeSpan waited) => State switch
    {
        UsedSpaceState.Measured or UsedSpaceState.Locked => true,
        UsedSpaceState.UnknownFileSystem or UsedSpaceState.Offline or UsedSpaceState.NotInitialised => waited >= Settling,
        _ => waited >= Patience,
    };

    public static UsedSpace OfFailedRead(int error) => new(error switch
    {
        LockedVolume       => UsedSpaceState.Locked,
        UnrecognisedVolume => UsedSpaceState.UnknownFileSystem,
        _                  => UsedSpaceState.ReadError,
    }, Error: error);

    /// <summary>The sum of the volumes, or why there is none: a part of the disk would pass for the whole.</summary>
    public static UsedSpace OfDisk(IReadOnlyCollection<UsedSpace> volumes) =>
        volumes.Count == 0 ? new(UsedSpaceState.NoVolume)
        : volumes.MinBy(v => v.State) is { State: not UsedSpaceState.Measured } worst ? worst
        : new(UsedSpaceState.Measured, volumes.Sum(v => v.Bytes));

    /// <summary>Whether a partition never holds a file system: the GPT reserved one, and the MBR extended ones
    /// that only contain other partitions.</summary>
    public static bool HoldsNoFiles(string? gptType, int? mbrType) =>
        string.Equals(gptType, "{e3c9e316-0b5c-4db8-817d-f92df00215ae}", StringComparison.OrdinalIgnoreCase) || mbrType is 0x05 or 0x0F;
}

/// <summary>Which disks may be compacted, and what the dialog says. Pure, so it is testable.</summary>
public static class DiskCompactRules
{
    public static readonly string HelpText = VmTransferRules.Bullets(
        "Shrinks the disk's file by freeing space the VM no longer uses.",
        "The files inside the VM are kept.",
        "Every method is safe while the VM is shut down or saved.",
        "Quick: frees unused blocks. Attached read-only. The standard for VHDX.",
        "Full: as Quick, and frees zero blocks. Attached read-only. For zeroed space.",
        "Trim: marks unused space only. Attached read-only. Before Already trimmed.",
        "Already trimmed: as Quick, finds less. Not attached. For use after Trim.",
        "Already zeroed: as Quick, finds less. Not attached. For zeroed or non-NTFS.",
        "Attached means attached to this PC. A run can succeed and free nothing.",
        "Measuring used space attaches the disk for a moment, read-only.");

    public const string StillAttached =
        "The disk is still attached to this PC, so the VM cannot start. Detach it in Disk Management or restart Windows.";

    /// <summary>Whether a failed measurement also rules out compacting. Used space need not be known.</summary>
    public static bool StopsCompacting(string failure) => failure.EndsWith(StillAttached, StringComparison.Ordinal);

    public static readonly IReadOnlyList<(CompactMode Mode, string Label, string Text)> Modes =
    [
        (CompactMode.Quick,      "Quick",           "Frees the space that the VM's file system reports as unused."),
        (CompactMode.Full,       "Full",            "As Quick, and also searches the whole disk for empty blocks. Slower."),
        (CompactMode.Retrim,     "Trim",            "Marks unused space but does not shrink the file. Follow it with Already trimmed."),
        (CompactMode.Pretrimmed, "Already trimmed", "Frees space that Trim, or the VM itself, has marked as unused."),
        (CompactMode.Prezeroed,  "Already zeroed",  "Frees space that a tool in the VM has filled with zeros."),
    ];

    /// <summary>Whether Hyper-V needs the disk attached read-only to this PC for <paramref name="mode"/>.</summary>
    public static bool NeedsAttach(CompactMode mode) => mode is CompactMode.Full or CompactMode.Quick or CompactMode.Retrim;

    /// <summary>Why a disk cannot be compacted now, or null when it can.</summary>
    /// <param name="disk">Null when the file could not be read.</param>
    /// <param name="runningVm">Another VM that is not stopped and uses the file, or a disk that depends on it.</param>
    /// <param name="isParent">Whether another disk depends on the file.</param>
    public static string? Refusal(string vmName, string state, DiskDetails? disk, string? runningVm, bool isParent, bool attached)
    {
        if (VmStorageRules.StoppedRefusal(vmName, state) is { } running) return running;
        if (runningVm is not null) return $"{runningVm} uses this disk and is not stopped.";
        if (disk is null) return "The disk could not be read.";
        if (disk.Format != DiskDetails.Vhdx) return "Only a VHDX disk can be compacted.";
        if (disk.Type == DiskDetails.Fixed) return "The disk has a fixed size, so there is nothing to free.";
        if (disk.Type is not (DiskDetails.Dynamic or DiskDetails.Differencing)) return "The kind of disk is unknown.";
        // Not documented as safe for a parent, and damage would reach every disk that depends on it.
        if (isParent) return "A checkpoint or another disk depends on this one.";
        return attached ? StillAttached : null;
    }
}
