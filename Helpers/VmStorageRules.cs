namespace HyperVManagerTray.Helpers;

/// <summary>What Hyper-V says about one virtual hard disk file.</summary>
/// <param name="Format"><see cref="Vhdx"/>, or another number for an older or shared format.</param>
public sealed record DiskDetails(string Path, int Format, int Type, string? Parent, long Capacity)
{
    public const int Vhdx = 3, VhdSet = 4, Fixed = 2, Dynamic = 3, Differencing = 4;

    /// <summary>In bytes, as are the sectors; zero when Hyper-V did not say.</summary>
    public long BlockSize { get; init; }
    public int LogicalSector { get; init; }
    public int PhysicalSector { get; init; }
}

public enum VmFileKind
{
    Configuration, Checkpoint, Disk,
    /// <summary>A disk that the VM's own disks depend on but that the VM does not name. Hyper-V leaves it in place.</summary>
    ParentDisk,
}

/// <param name="Group">What the file belongs to, as shown: a disk's checkpoint files carry the disk's name.</param>
/// <param name="Size">Null when the file could not be read.</param>
public sealed record VmFile(VmFileKind Kind, string Group, string Path, long? Size);

/// <summary>Where a VM's files are.</summary>
/// <param name="Roots">The folders Hyper-V keeps the configuration, checkpoints and paging file in.</param>
/// <param name="OwnFolder">The folder that holds this VM only, or null when it has none.</param>
public sealed record VmFiles(string Id, string Name, string State, bool HasPhysicalDisk,
    IReadOnlyList<string> Roots, IReadOnlyList<VmFile> Files, string? OwnFolder);

/// <summary>One line in the list of a VM's files.</summary>
/// <param name="Path">The folder the first file is in.</param>
/// <param name="Details">Every file, one per line.</param>
public sealed record VmFileRow(string Label, string Path, string Details, long? Size, bool Outside);

/// <summary>Where a VM's files belong, and when they may be moved. Pure, so it is testable.</summary>
public static class VmStorageRules
{
    public static readonly string HelpText = VmTransferRules.Bullets(
        "Moves the configuration, checkpoints and disks to one folder.",
        "The folder is named after the VM.",
        "The VM must be shut down or saved.",
        "A running VM is shut down only after a question.",
        "Each file is copied, then the original is deleted.",
        "The target disk needs space for all the files.",
        "Only empty folders are deleted from the VM's old folder.",
        "A parent disk shared with other VMs stays where it is.");

    public const string DefaultFolderText = "Applies to all new VMs on this PC until it is changed.";

    public static string ShutDownPrompt(string vmName) =>
        $"{vmName} is running.\n\nShut it down and then move its files?";

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or lies in it.</summary>
    public static bool IsInside(string path, string folder)
    {
        static string Closed(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
        return Closed(path).StartsWith(Closed(folder), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The VM's configuration folder when it holds this VM only, else null. Read by VM ID, so a
    /// renamed VM keeps its folder.</summary>
    /// <param name="otherVmPaths">Configuration folders and disks of every other VM.</param>
    public static string? OwnFolder(string configurationRoot, string? defaultRoot, IEnumerable<string> otherVmPaths)
    {
        if (!Path.IsPathFullyQualified(configurationRoot)) return null;
        var folder = Path.GetFullPath(configurationRoot);
        if (Path.GetPathRoot(folder) is { } drive && IsInside(drive, folder)) return null;
        if (defaultRoot is { Length: > 0 } && IsInside(defaultRoot, folder)) return null;
        return otherVmPaths.Any(p => Path.IsPathFullyQualified(p) && IsInside(p, folder))
            ? null : Path.TrimEndingDirectorySeparator(folder);
    }

    public static bool IsOutside(VmFile file, string? ownFolder) => ownFolder is null || !IsInside(file.Path, ownFolder);

    public static string Destination(string root, string vmName) => Path.Combine(root, VmTransferRules.FolderName(vmName));

    /// <summary>Why a VM in <paramref name="state"/> cannot be moved even after a shutdown, or null.</summary>
    public static string? StateRefusal(string vmName, string state) =>
        state == "Running" ? null : StoppedRefusal(vmName, state);

    /// <summary><see cref="StateRefusal"/> once a folder is chosen. Before that nothing is refused.</summary>
    public static string? ChoiceRefusal(string? root, string vmName, string state) =>
        root is null ? null : StateRefusal(vmName, state);

    /// <summary>Why the files of a VM in <paramref name="state"/> cannot be changed now, or null.</summary>
    public static string? StoppedRefusal(string vmName, string state) => state is "Off" or "Saved" ? null
        : $"{vmName} is not stopped (its state is {state}). Shut it down or save it first.";

    /// <summary>Why the files cannot be moved to <paramref name="target"/>, the VM's folder there, or null.</summary>
    /// <param name="freeBytes">Free space on the target's volume, or null when it could not be read.</param>
    public static string? MoveRefusal(VmFiles vm, string target, bool targetHasFiles, long? freeBytes)
    {
        if (vm.HasPhysicalDisk) return $"{vm.Name} uses a physical disk directly, so its files cannot be moved.";

        var moved = Moved(vm).ToList();
        if (moved.Where(f => f.Kind == VmFileKind.Disk).GroupBy(f => Path.GetFileName(f.Path), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1) is { } same)
            return $"Two disks are named {same.Key}, and one folder cannot hold both. Rename one first.";

        if (vm.OwnFolder is { } own && IsInside(target, own)) return "This is inside the VM's current folder. Choose another folder.";
        if (targetHasFiles) return $"{target} already holds files. Choose another folder.";

        if (moved.FirstOrDefault(f => f.Kind == VmFileKind.Disk && f.Size is null) is { } unread)
            return $"{Path.GetFileName(unread.Path)} could not be read, so nothing can be moved.";
        if (freeBytes is null) return "The free space there could not be read.";
        long needed = moved.Sum(f => f.Size ?? 0);
        return needed > freeBytes ? $"Not enough space: {SizeText(needed)} needed, {SizeText(freeBytes.Value)} free." : null;
    }

    private static IEnumerable<VmFile> Moved(VmFiles vm) => vm.Files.Where(f => f.Kind != VmFileKind.ParentDisk);

    /// <summary>What a move to <paramref name="target"/> should have moved, but Hyper-V reports elsewhere.</summary>
    public static IReadOnlyList<string> LeftBehind(VmFiles after, string target) =>
        [.. Moved(after).Select(f => f.Path).Concat(after.Roots).Where(p => !IsInside(p, target))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Where the files are after a move that did not finish.</summary>
    public static string Whereabouts(VmFiles after) => "Hyper-V reports its files in: " + string.Join("; ",
        after.Files.Select(f => Path.GetDirectoryName(f.Path) ?? f.Path).Distinct(StringComparer.OrdinalIgnoreCase)) + ".";

    /// <summary>One row for the configuration, one per disk and one for the checkpoints. Disks past
    /// <paramref name="maxDisks"/> share the last row, so the list never needs scrolling.</summary>
    public static IReadOnlyList<VmFileRow> Rows(VmFiles vm, int maxDisks)
    {
        var rows  = new List<VmFileRow>();
        var disks = vm.Files.Where(f => f.Kind is VmFileKind.Disk or VmFileKind.ParentDisk)
            .GroupBy(f => f.Group, StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()).ToList();
        int single = disks.Count > maxDisks ? maxDisks - 1 : disks.Count;

        Add("Configuration", [.. vm.Files.Where(f => f.Kind == VmFileKind.Configuration)]);
        foreach (var disk in disks.Take(single)) Add(Path.GetFileName(disk[0].Group), disk);
        if (single < disks.Count) Add($"{disks.Count - single} more disks", [.. disks.Skip(single).SelectMany(d => d)]);
        Add("Checkpoints", [.. vm.Files.Where(f => f.Kind == VmFileKind.Checkpoint)]);
        return rows;

        void Add(string label, List<VmFile> files)
        {
            if (files.Count == 0) return;
            rows.Add(new VmFileRow(label, Path.GetDirectoryName(files[0].Path) ?? files[0].Path, string.Join('\n', files.Select(f => f.Path)),
                files.Any(f => f.Size is null) ? null : files.Sum(f => f.Size), files.Any(f => IsOutside(f, vm.OwnFolder))));
        }
    }

    public static string SizeText(long? bytes) => bytes switch
    {
        null => "Not found",
        >= 1L << 30 => $"{bytes.Value / (double)(1L << 30):N1} GB",
        _ => $"{bytes.Value / (double)(1L << 20):N1} MB",
    };
}
