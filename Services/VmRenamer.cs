using System.Management;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using static HyperVManagerTray.Services.HyperVWmi;

namespace HyperVManagerTray.Services;

/// <param name="Others">The names of the other VMs on this PC.</param>
/// <param name="Disks">The attached disk files named after the VM.</param>
/// <param name="Beside">Every file in the folders of those disks.</param>
/// <param name="DiskRefusal">Why no disk file can be renamed now, or null.</param>
public sealed record VmRenameOffer(string Id, string Name, IReadOnlyList<string> Others, IReadOnlyList<VmDiskFile> Disks,
    IReadOnlySet<string> Beside, string? DiskRefusal);

/// <summary>Gives a VM another name in Hyper-V, in any state, and its disk files while it is off. BLOCKING.</summary>
public sealed class VmRenamer(ILogger log)
{
    /// <exception cref="VmTransferException">The VM is not on this host.</exception>
    public VmRenameOffer Read(string vmId)
    {
        var scope = Connect();
        var name  = "";
        var state = "";
        var found = false;
        var others = new List<string>();
        foreach (var vm in AllVms(scope))
            using (vm)
            {
                var shown = vm["ElementName"] as string ?? "";
                if (!HostIdentity.Same(vm["Name"] as string, vmId)) { others.Add(shown); continue; }
                (found, name, state) = (true, shown, StateOf(vm));
            }
        if (!found) throw new VmTransferException("The VM is no longer on this host.");

        using var target   = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        using var settings = SettingsOf(target);
        var attached = DiskFilesOf(settings);
        var named    = attached.Where(file => VmRenameRules.IsNamedAfter(file, name)).ToList();
        var beside   = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (named.Count == 0) return new VmRenameOffer(vmId, name, others, [], beside, null);

        var checkpoints = CheckpointsOf(target);
        foreach (var checkpoint in checkpoints) checkpoint.Dispose();
        var refusal = VmRenameRules.DiskRefusal(state, checkpoints.Count > 0);
        var needed  = refusal is null ? NeededElsewhere(scope, vmId, attached) : [];
        foreach (var folder in named.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase))
            try { if (folder is not null) beside.UnionWith(Directory.GetFiles(folder)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // checked again before a file is renamed
        return new VmRenameOffer(vmId, name, others,
            [.. named.Select(file => new VmDiskFile(file, needed.Contains(file) ? "another disk or VM uses it" : null))], beside, refusal);
    }

    /// <summary>The files that other VMs use, and every file that a disk of any VM depends on.</summary>
    private static HashSet<string> NeededElsewhere(ManagementScope scope, string vmId, List<string> attached)
    {
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in attached) needed.UnionWith(DiskChain(scope, file).Skip(1).Select(c => c.Path));
        foreach (var vm in AllVms(scope))
            using (vm)
            {
                if (HostIdentity.Same(vm["Name"] as string, vmId)) continue;
                using var settings = SettingsOf(vm);
                var files = DiskFilesOf(settings);
                foreach (var checkpoint in CheckpointsOf(vm))
                    using (checkpoint) files.AddRange(DiskFilesOf(checkpoint));
                foreach (var file in files) needed.UnionWith(DiskChain(scope, file).Select(c => c.Path));
            }
        return needed;
    }

    /// <param name="renamed">Runs once Hyper-V has the new name, whatever happens to the disk files.</param>
    /// <returns>How it ended.</returns>
    /// <exception cref="VmTransferException">Refused, or something kept the old name; the text says what.</exception>
    public string Rename(string vmId, string name, bool disksToo, Action renamed)
    {
        // Another VM may have taken the name while the window was open.
        var before = Read(vmId);
        if (VmRenameRules.Check(name, before.Name, before.Others).Refusal is { } refusal) throw new VmTransferException(refusal);

        var scope = Connect();
        using var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        string? warning;
        using (var settings = SettingsOf(vm))
        {
            settings["ElementName"] = name;
            using var result = Invoke(scope, "ModifySystemSettings", p => p["SystemSettings"] = settings.GetText(TextFormat.WmiDtd20));
            warning = Finish(scope, result, progress: null, CancellationToken.None);
        }
        log.LogInformation("Rename: '{Vm}' ({Id}) is now '{Name}'", before.Name, vmId, name);

        var outcome  = $"{before.Name} is renamed to {name}." + (warning is null ? "" : $" Hyper-V added a warning: {warning}");
        var problems = new List<string>();
        try { renamed(); }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Rename: the settings of this app still hold '{Vm}'", before.Name);
            problems.Add($"The settings of this app still hold the old name: {ex.Message}");
        }
        if (disksToo && before.Disks.Count > 0)
        {
            if (before.DiskRefusal is { } kept) problems.Add(kept);
            else RenameDisks(scope, vm, before, name, problems);
        }
        return problems.Count == 0 ? outcome : throw new VmTransferException($"{outcome} {string.Join(" ", problems)}");
    }

    private void RenameDisks(ManagementScope scope, ManagementObject vm, VmRenameOffer before, string name, List<string> problems)
    {
        var changes = VmRenameRules.DiskChanges(before.Disks, before.Name, name, Path.Exists).Where(c => c.Kept is null).ToList();
        using var settings = SettingsOf(vm);
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            using (storage)
            {
                if (FileOf(storage) is not { } file || !IsHardDisk(storage)) continue;
                if (changes.FirstOrDefault(c => string.Equals(c.From, file, StringComparison.OrdinalIgnoreCase)) is not { } change) continue;
                try
                {
                    VmRenameRules.RenameDisk(change, File.Move, () => PointDiskAt(scope, storage, change.To),
                        () => { storage.Get(); return FileOf(storage); });
                    log.LogInformation("Rename: disk '{From}' is now '{To}'", change.From, change.To);
                }
                catch (VmTransferException ex)
                {
                    log.LogWarning(ex, "Rename: disk '{From}' failed", change.From);
                    problems.Add(ex.Message);
                }
            }
    }

    private static string? FileOf(ManagementObject storage) =>
        storage["HostResource"] is string[] { Length: > 0 } files && !string.IsNullOrEmpty(files[0]) ? files[0] : null;
}
