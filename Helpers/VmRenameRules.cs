namespace HyperVManagerTray.Helpers;

/// <summary>An attached disk file whose name contains the VM's name.</summary>
/// <param name="Kept">Why the file must keep its name, or null.</param>
public sealed record VmDiskFile(string Path, string? Kept);

/// <param name="Kept">Why the file keeps its name after all, or null when it is renamed.</param>
public sealed record DiskNameChange(string From, string To, string? Kept)
{
    public string Text => Kept is null
        ? $"{Path.GetFileName(From)} → {Path.GetFileName(To)}" : $"{Path.GetFileName(From)} keeps its name: {Kept}";
}

/// <summary>What a VM on this PC may be renamed to, and what its disk files are named then. Testable without a host.</summary>
public static class VmRenameRules
{
    public static readonly string HelpText = VmTransferRules.Bullets(
        "The name changes in every state. The VM does not restart.",
        "Disk files that contain the old name can get the new one.",
        "Disk files are renamed only while the VM is shut down.",
        "Folders keep their names.",
        "The computer name inside the VM does not change.");

    /// <summary>Whether the name can be given to the VM. A name that is unchanged is no mistake, so it has no refusal.</summary>
    /// <param name="others">The names of the other VMs on this PC. Hyper-V itself allows two VMs with one name.</param>
    public static (bool Accepted, string? Refusal) Check(string name, string current, IEnumerable<string> others)
    {
        if (name.Trim() == current) return (false, null);
        var refusal = VmCloneRules.NameRefusal(name, others);
        return (refusal is null, refusal);
    }

    /// <summary>Why no disk file can be renamed now, or null.</summary>
    public static string? DiskRefusal(string state, bool hasCheckpoints) =>
        state != "Off" ? "Disk files can be renamed only while the VM is shut down."
        : hasCheckpoints ? "Disk files cannot be renamed while the VM has checkpoints." : null;

    /// <summary><paramref name="text"/> with the old VM name replaced, in any case.</summary>
    public static string WithNewName(string text, string oldName, string newName) =>
        oldName.Length == 0 ? text : text.Replace(oldName, newName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the file is an ordinary disk with the VM's name in its own name. A checkpoint file is not.</summary>
    public static bool IsNamedAfter(string file, string vmName) =>
        vmName.Length > 0 && Path.GetExtension(file).ToUpperInvariant() is ".VHD" or ".VHDX"
        && Path.GetFileNameWithoutExtension(file).Contains(vmName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The new names, for the files whose name changes at all.</summary>
    /// <param name="exists">Whether something already has the path given.</param>
    public static IReadOnlyList<DiskNameChange> DiskChanges(IEnumerable<VmDiskFile> disks, string oldName, string newName,
        Func<string, bool> exists)
    {
        var changes = new List<DiskNameChange>();
        var given   = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in disks)
        {
            if (!IsNamedAfter(disk.Path, oldName)) continue;
            var file = WithNewName(Path.GetFileNameWithoutExtension(disk.Path), oldName, newName) + Path.GetExtension(disk.Path);
            var to   = Path.Combine(Path.GetDirectoryName(disk.Path) ?? "", file);
            if (to == disk.Path) continue;
            // A change of case alone finds the file itself.
            var taken = !string.Equals(to, disk.Path, StringComparison.OrdinalIgnoreCase) && exists(to) || given.Contains(to);
            var kept  = disk.Kept ?? (taken ? $"{file} already exists" : null);
            if (kept is null) given.Add(to);
            changes.Add(new DiskNameChange(disk.Path, to, kept));
        }
        return changes;
    }

    /// <summary>Renames a disk file and points the VM at it. The file gets its old name back when that fails, so the
    /// VM never names a missing file.</summary>
    /// <param name="pointsAt">The file Hyper-V says the VM uses now.</param>
    /// <exception cref="VmTransferException">The disk kept its name, or could not get it back.</exception>
    public static void RenameDisk(DiskNameChange disk, Action<string, string> move, Action repoint, Func<string?> pointsAt)
    {
        var file = Path.GetFileName(disk.From);
        try { move(disk.From, disk.To); }
        catch (Exception ex) { throw new VmTransferException($"{file} was not renamed: {ex.Message}", ex); }

        try { repoint(); }
        catch (Exception ex)
        {
            // Hyper-V may have made the change before the answer was lost.
            string? now = null;
            try { now = pointsAt(); } catch (Exception) { }
            if (string.Equals(now, disk.To, StringComparison.OrdinalIgnoreCase)) return;

            try { move(disk.To, disk.From); }
            catch (Exception back)
            {
                throw new VmTransferException($"The VM does not start until {disk.To} is renamed back to {file}. "
                    + $"Hyper-V did not accept the new name: {ex.Message} The file did not get its old name back: {back.Message}", ex);
            }
            throw new VmTransferException($"{file} was not renamed: {ex.Message}", ex);
        }
    }
}
