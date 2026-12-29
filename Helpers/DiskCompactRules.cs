namespace HyperVManagerTray.Helpers;

/// <summary>The modes of <c>CompactVirtualHardDisk</c>, by its numbers.</summary>
public enum CompactMode : ushort { Full = 0, Quick = 1, Retrim = 2, Pretrimmed = 3, Prezeroed = 4 }

/// <param name="Refusal">Why the disk cannot be compacted, or null when it can.</param>
public sealed record CompactableDisk(string Path, long? FileSize, long? Capacity, string? Refusal);

/// <summary>Which disks may be compacted, and what the dialog says. Pure, so it is testable.</summary>
public static class DiskCompactRules
{
    public static readonly string HelpText = VmTransferRules.Bullets(
        "Shrinks the disk's file by freeing space the VM no longer uses.",
        "The files inside the VM are kept.",
        "Every method is safe while the VM is shut down or saved.",
        "Quick, Full and Trim attach the disk read-only to this PC.",
        "Attaching finds unused space on Windows (NTFS) disks.",
        "Already trimmed and Already zeroed do not attach it.",
        "Methods that do not attach the disk find less.",
        "Measuring used space attaches the disk for a moment, read-only.");

    public const string StillAttached =
        "The disk is still attached to this PC, so the VM cannot start. Detach it in Disk Management or restart Windows.";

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
