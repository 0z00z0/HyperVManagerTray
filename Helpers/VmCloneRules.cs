namespace HyperVManagerTray.Helpers;

/// <summary>One disk of the VM to clone.</summary>
/// <param name="Place">Its controller and slot, from <see cref="VmCloneRules.PlaceOf"/>.</param>
/// <param name="Chain">The disk, the one it depends on, and so on. Details are null for a file that could not be read.</param>
public sealed record CloneDisk(string Place, string Path, IReadOnlyList<(string Path, DiskDetails? Details)> Chain,
    bool Shared, bool PersistentMemory);

/// <summary>What a clone needs to know about its source.</summary>
/// <param name="StartsWithPc">The VM always starts together with the PC.</param>
/// <param name="AssignedDevices">PCI Express devices of the PC that are given to the VM.</param>
public sealed record CloneSource(string Id, string Name, string State, VmSummary Hardware, IReadOnlyList<CloneDisk> Disks,
    bool HasPhysicalDisk, bool Shielded, bool GuestStateIsolated, bool HasVirtualTpm, bool StartsWithPc,
    int AssignedDevices, int FibreChannelAdapters);

/// <summary>An empty disk to create.</summary>
/// <param name="BlockSize">Zero lets Hyper-V choose, as it does for the sector sizes.</param>
public sealed record NewDisk(string Place, string SourcePath, string Path, int Type, long Capacity,
    long BlockSize, int LogicalSector, int PhysicalSector);

/// <summary>What a clone with empty disks copies, leaves out and refuses. Pure, so it is testable.</summary>
public static class VmCloneRules
{
    public const string CopyStep  = "Copying the settings.";
    public const string DisksStep = "Creating disks.";

    /// <summary>The longest name Hyper-V accepts.</summary>
    public const int MaxName = 100;

    private const long Megabyte = 1L << 20;

    // An empty VHDX: its header, log, block table and metadata take at least 1 MB each.
    private const long EmptyDiskBytes = 4 * Megabyte;

    private const int MaxDiskSizes = 3;

    public static readonly string HelpText = VmTransferRules.Bullets(
        "Creates a new VM with the same settings as this one.",
        "The disks have the same number, type and size, and are empty.",
        "Checkpoints are not copied.",
        "A virtual TPM keeps the identity of the original, and the certificates of the original on this PC open it.",
        "The VM must be shut down, and is not changed.",
        "The new VM is not started.");

    public static readonly string NoteText = VmTransferRules.Bullets(
        "Disks are created empty.",
        "MAC addresses are new.");

    /// <summary>Why the VM cannot be cloned, or null.</summary>
    public static string? SourceRefusal(CloneSource vm)
    {
        if (VmTransferRules.OffRefusal(vm.Name, vm.State, "cloned") is { } state) return state;
        if (vm.Shielded) return $"{vm.Name} is a shielded VM and cannot be cloned.";
        if (vm.GuestStateIsolated) return $"{vm.Name} uses guest state isolation and cannot be cloned.";
        if (vm.HasPhysicalDisk) return $"{vm.Name} uses a physical disk directly and cannot be cloned.";
        foreach (var disk in vm.Disks)
        {
            var file = Path.GetFileName(disk.Path);
            if (disk.Shared) return $"The disk {file} is shared between VMs, so {vm.Name} cannot be cloned.";
            if (disk.PersistentMemory) return $"The disk {file} is persistent memory, so {vm.Name} cannot be cloned.";
            // The first file decides the type, so a chain that ends before it is not known well enough.
            if (disk.Chain.Count == 0 || disk.Chain[^1].Details is null or { Type: DiskDetails.Differencing })
                return $"The disk file {(disk.Chain.Count == 0 ? file : Path.GetFileName(disk.Chain[^1].Path))} could not be read, so {vm.Name} cannot be cloned.";
        }
        return null;
    }

    /// <summary>Why the new VM cannot have the name, or null.</summary>
    /// <param name="existing">The names of the VMs on this PC.</param>
    public static string? NameRefusal(string name, IEnumerable<string> existing)
    {
        name = name.Trim();
        if (name.Length == 0) return "Enter a name.";
        if (name.Length > MaxName) return $"A name can have at most {MaxName} characters.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "A name cannot contain \\ / : * ? \" < > or |.";
        return existing.Contains(name, StringComparer.OrdinalIgnoreCase) ? $"A VM named {name} already exists." : null;
    }

    /// <summary>"Name copy", or with a number when that is taken.</summary>
    public static string DefaultName(string vmName, IReadOnlyCollection<string> existing)
    {
        var clean = VmTransferRules.FolderName(vmName);
        for (int n = 1; ; n++)
        {
            var suffix = n == 1 ? " copy" : $" copy {n}";
            var name   = clean[..Math.Min(clean.Length, MaxName - suffix.Length)] + suffix;
            if (NameRefusal(name, existing) is null) return name;
        }
    }

    /// <summary>Why the path itself cannot hold a VM, or null. The disk behind it is checked elsewhere.</summary>
    public static string? PathRefusal(string path) =>
        path.Length == 0 ? "Choose a folder."
        : ExportDestination.IsShare(path) ? "Choose a folder on a disk in this PC."
        : ExportDestination.IsFullPath(path) ? null : @"Enter a full path, such as C:\VMs.";

    /// <summary>Why there is no room for the new disks, or null. A fixed disk takes its full size at once.</summary>
    public static string? SpaceRefusal(CloneSource vm, long? freeBytes)
    {
        if (freeBytes is null) return "The free space there could not be read.";
        var needed = NewDisks(vm, "").Sum(d => EmptyDiskBytes + (d.Type == DiskDetails.Fixed ? d.Capacity : 0));
        return needed > freeBytes
            ? $"Not enough space: {VmStorageRules.SizeText(needed)} needed, {VmStorageRules.SizeText(freeBytes)} free." : null;
    }

    /// <summary>The empty disks to create in <paramref name="folder"/>: one for each disk of the source, with a file
    /// name of its own.</summary>
    /// <param name="newVmName">Takes the place of the source's name in the file names; null keeps them.</param>
    public static IReadOnlyList<NewDisk> NewDisks(CloneSource vm, string folder, string? newVmName = null)
    {
        var used  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disks = new List<NewDisk>();
        foreach (var disk in vm.Disks)
        {
            var (current, first) = (disk.Chain[0].Details!, disk.Chain[^1].Details!);
            // A checkpoint file is named after the disk it started from.
            var named = disk.Chain.Select(c => c.Path).FirstOrDefault(p => !IsCheckpointFile(p)) ?? disk.Path;
            var stem  = Path.GetFileNameWithoutExtension(named);
            if (newVmName is not null) stem = VmRenameRules.WithNewName(stem, vm.Name, newVmName);
            var name  = stem;
            for (int n = 2; !used.Add(name); n++) name = $"{stem} ({n})";
            disks.Add(new NewDisk(disk.Place, disk.Path, Path.Combine(folder, name + ".vhdx"),
                first.Type == DiskDetails.Fixed ? DiskDetails.Fixed : DiskDetails.Dynamic, current.Capacity,
                IsVhdxBlock(first.BlockSize) ? first.BlockSize : 0, Sector(first.LogicalSector), Sector(first.PhysicalSector)));
        }
        return disks;
    }

    private static bool IsCheckpointFile(string path) => Path.GetExtension(path).StartsWith(".avhd", StringComparison.OrdinalIgnoreCase);

    private static bool IsVhdxBlock(long size) => size is >= Megabyte and <= 256 * Megabyte && long.IsPow2(size);

    private static int Sector(int size) => size is 512 or 4096 ? size : 0;

    /// <summary>Whether the file is a virtual hard disk of any kind, by its name.</summary>
    public static bool IsDiskFile(string path) => Path.GetExtension(path).ToUpperInvariant()
        is ".VHD" or ".VHDX" or ".AVHD" or ".AVHDX" or ".VHDS" or ".VHDPMEM";

    /// <summary>The controller and slot in a storage entry's <c>InstanceID</c>: what follows the VM ID.</summary>
    public static string PlaceOf(string instanceId) => instanceId.IndexOf('\\') is >= 0 and var at ? instanceId[(at + 1)..] : "";

    /// <summary>The new disk for an entry of the copy, by its place or else by the source's file it still names; null when neither fits.</summary>
    public static NewDisk? DiskFor(IReadOnlyList<NewDisk> disks, string instanceId, string file) =>
        disks.FirstOrDefault(d => d.Place.Length > 0 && string.Equals(d.Place, PlaceOf(instanceId), StringComparison.OrdinalIgnoreCase))
        ?? disks.FirstOrDefault(d => string.Equals(d.SourcePath, file, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the copy uses each new disk once and no other file.</summary>
    public static bool UsesOnly(IReadOnlyList<string> files, IReadOnlyList<NewDisk> disks) =>
        files.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(
            disks.Select(d => d.Path).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    /// <summary>What the new VM gets, one line each. What could not be read is left out.</summary>
    public static IReadOnlyList<(string Label, string Value)> Copied(CloneSource vm)
    {
        var lines = new List<(string, string)>();
        foreach (var item in VmSummaryUi.Items(vm.Hardware, 0, 0))
            switch (item.Icon)
            {
                case SummaryIcon.Processor: lines.Add(("Processors", item.Value)); break;
                case SummaryIcon.Memory:
                    lines.Add(("Memory", item.Note.Length == 0 ? item.Value : $"{item.Value} at start, {item.Note} dynamic"));
                    break;
                case SummaryIcon.Network: lines.Add(("Network adapters", item.Value)); break;
            }
        if (vm.Disks.Count > 0) lines.Add(("Disks", $"{vm.Disks.Count} · {DiskSizes(vm)}"));
        if (vm.HasVirtualTpm) lines.Add(("Virtual TPM", "Yes"));
        if (vm.StartsWithPc) lines.Add(("Automatic start", "Always, with this PC"));
        return lines;
    }

    private static string DiskSizes(CloneSource vm)
    {
        var sizes = NewDisks(vm, "").GroupBy(d => (d.Capacity, d.Type)).Select(g => (g.Count() > 1 ? $"{g.Count()} × " : "")
            + VmSummaryUi.Size(g.Key.Capacity) + (g.Key.Type == DiskDetails.Fixed ? " fixed" : " dynamic")).ToList();
        return string.Join(", ", sizes.Take(MaxDiskSizes)) + (sizes.Count > MaxDiskSizes ? " and more" : "");
    }

    /// <summary>The devices the new VM does not get, one line each.</summary>
    public static IReadOnlyList<string> LeftOut(CloneSource vm)
    {
        var lines = new List<string>();
        if (vm.AssignedDevices > 0) lines.Add(Count(vm.AssignedDevices, "directly assigned device"));
        if (vm.FibreChannelAdapters > 0) lines.Add(Count(vm.FibreChannelAdapters, "virtual Fibre Channel adapter"));
        return lines;

        static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";
    }
}
