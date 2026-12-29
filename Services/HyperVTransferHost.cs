using System.Management;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using static HyperVManagerTray.Services.HyperVWmi;

namespace HyperVManagerTray.Services;

/// <summary>Exports and registers VMs through <c>Msvm_VirtualSystemManagementService</c>. BLOCKING. An import
/// is a planned VM first, which cannot start: it is corrected for this PC, then made real or removed.</summary>
public sealed partial class HyperVTransferHost(ILogger log) : IVmTransferHost
{
    // What a network card that has never been given an address holds; Hyper-V assigns one at first start.
    private const string NoMacAddress = "000000000000";

    public VmTransferFacts Read(string vmId)
    {
        var scope = Connect();
        using var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        using var settings = SettingsOf(vm);

        bool needsCertificates = false;
        foreach (var security in Related(settings, "Msvm_SecuritySettingData"))
            using (security)
                needsCertificates |= security["TpmEnabled"] is true || security["EncryptStateAndVmMigrationTraffic"] is true;

        return new VmTransferFacts(HostIdentity.Bare(vm["Name"] as string), vm["ElementName"] as string ?? "",
            WmiVmMapper.MapState(Convert.ToUInt16(vm["EnabledState"])), needsCertificates);
    }

    public VmHardware ReadHardware(string vmId)
    {
        var facts = Read(vmId);
        var scope = Connect();
        using var vm       = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        using var settings = SettingsOf(vm);
        using var cpu      = Related(settings, "Msvm_ProcessorSettingData", Component).First();
        using var memory   = Related(settings, "Msvm_MemorySettingData", Component).First();

        int checkpoints = CountOf(Related(vm, "Msvm_VirtualSystemSettingData", "Msvm_SnapshotOfVirtualSystem"));
        int cards = CountOf(Related(settings, "Msvm_SyntheticEthernetPortSettingData", Component))
                  + CountOf(Related(settings, "Msvm_EmulatedEthernetPortSettingData", Component));

        return new VmHardware(facts.Id, facts.Name, facts.State,
            (settings["VirtualSystemSubType"] as string ?? "").EndsWith(":2", StringComparison.Ordinal) ? 2 : 1,
            Convert.ToInt32(cpu["VirtualQuantity"]), Convert.ToInt64(memory["VirtualQuantity"]),
            memory["DynamicMemoryEnabled"] is true, settings["SecureBootEnabled"] is true, facts.HasVirtualTpm,
            // A checkpoint leaves differencing disks, and is refused by name rather than by its disks.
            checkpoints, checkpoints > 0 ? [] : DisksOf(scope, settings, facts.Name), cards);
    }

    private static int CountOf(List<ManagementObject> objects)
    {
        foreach (var o in objects) o.Dispose();
        return objects.Count;
    }

    /// <summary>The VM's disk files in controller order: IDE before SCSI, so the usual boot disk is first.</summary>
    private static List<string> DisksOf(ManagementScope scope, ManagementObject settings, string vmName)
    {
        foreach (var drive in Related(settings, "Msvm_ResourceAllocationSettingData", Component))
            using (drive)
                if (IsPhysicalDisk(drive))
                    throw new VmTransferException($"{vmName} uses a physical disk directly. Only virtual hard disks can be exported.");

        var disks = new List<(string Path, bool Scsi, string Controller, int Slot)>();
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            using (storage)
            {
                if (!IsHardDisk(storage) || storage["HostResource"] is not string[] { Length: > 0 } files) continue;
                using var drive      = Get(scope, (string)storage["Parent"]);
                using var controller = Get(scope, (string)drive["Parent"]);
                bool scsi = (controller["ResourceSubType"] as string ?? "").Contains("SCSI", StringComparison.OrdinalIgnoreCase);
                _ = int.TryParse(drive["AddressOnParent"] as string, out int slot);
                RefuseDifferencing(scope, files[0]);
                disks.Add((files[0], scsi, scsi ? controller["InstanceID"] as string ?? "" : controller["Address"] as string ?? "", slot));
            }
        return [.. disks.OrderBy(d => d.Scsi).ThenBy(d => d.Controller, StringComparer.Ordinal).ThenBy(d => d.Slot).Select(d => d.Path)];
    }

    private static void RefuseDifferencing(ManagementScope scope, string file)
    {
        if (ReadDisk(scope, file).Type == DiskDetails.Differencing)
            throw new VmTransferException($"The disk {Path.GetFileName(file)} depends on another disk file, so it is not complete on its own. Merge it in Hyper-V Manager first.");
    }

    public bool VmExists(string vmId)
    {
        using var vm = FindVm(Connect(), vmId);
        return vm is not null;
    }

    public string DefaultVmFolder()
    {
        return HyperVWmi.DefaultVmFolder(Connect())
            ?? throw new VmTransferException("Hyper-V did not say where it keeps new VMs, so nothing was imported.");
    }

    public IReadOnlyList<VmFile> ReadFiles(string vmId) => new VmFilesHost(log).Read(vmId).Files;

    public void SetDefaultVmFolder(string folder) => VmFilesHost.SetDefaultFolder(folder);

    public string? ExportVm(string vmId, string folder, IProgress<int> progress, CancellationToken ct)
    {
        var scope = Connect();
        using var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        return Export(scope, vm, folder, options =>
        {
            options["CopySnapshotConfiguration"] = (byte)0;   // every checkpoint
            options["CopyVmRuntimeInformation"]  = true;
            options["CopyVmStorage"]             = true;
        }, progress, ct);
    }

    private static string? Export(ManagementScope scope, ManagementObject vm, string folder, Action<ManagementObject> choose,
        IProgress<int>? progress, CancellationToken ct)
    {
        using var kind    = new ManagementClass(scope, new ManagementPath("Msvm_VirtualSystemExportSettingData"), null);
        using var options = kind.CreateInstance();
        choose(options);
        options["CreateVmExportSubdirectory"] = false;     // the folder is the VM's own already

        using var result = Invoke(scope, "ExportSystemDefinition", p =>
        {
            p["ComputerSystem"]    = vm.Path.Path;
            p["ExportDirectory"]   = folder;
            p["ExportSettingData"] = options.GetText(TextFormat.WmiDtd20);
        });
        return Finish(scope, result, progress, ct);
    }

    public ImportedVm Register(string folder, string? newName, Action<string> step, CancellationToken ct)
    {
        var scope = Connect();
        var root  = ExportedFiles.Locate(folder);
        var notes = new List<string>();
        string InExport(ManagementObject storage, string file)
        {
            var here = Path.Combine(root, ExportedFiles.Disks, Path.GetFileName(file));
            return File.Exists(here) ? here
                : throw new VmTransferException($"The disk {Path.GetFileName(file)} is missing from the export, so the VM was not imported.");
        }

        var (vmId, name) = Define(scope, root, root, newName, step, (planned, settings) =>
        {
            PointDisksAt(scope, settings, InExport, notes);
            foreach (var checkpoint in Related(planned, "Msvm_VirtualSystemSettingData", "Msvm_SnapshotOfVirtualSystem"))
                using (checkpoint) PointDisksAt(scope, checkpoint, InExport, notes: null);
            DropUnknownSwitches(scope, settings, notes);
        }, ct);

        // No throwing past this point: a failure makes the caller delete the registered VM's files.
        return new ImportedVm(vmId, name, notes);
    }

    /// <summary>Makes a VM of the definition in one folder, kept in another. A failure or cancel removes it.</summary>
    /// <param name="correct">Given the planned VM and its settings before the name and folders are set.</param>
    private (string Id, string Name) Define(ManagementScope scope, string definition, string root, string? newName,
        Action<string> step, Action<ManagementObject, ManagementObject> correct, CancellationToken ct)
    {
        var checkpoints = Path.Combine(definition, ExportedFiles.Checkpoints);
        step(ImportProgressRules.DefineStep);
        using var planned = ImportPlanned(scope, ExportedFiles.DefinitionIn(definition),
            Directory.Exists(checkpoints) ? checkpoints : definition, newId: newName is not null, ct);
        var vmId = HostIdentity.Bare(planned["Name"] as string);
        var name = newName ?? planned["ElementName"] as string ?? "";
        try
        {
            using var settings = SettingsOf(planned);
            step(ImportProgressRules.DisksStep);
            correct(planned, settings);
            if (newName is not null) ResetMacAddresses(scope, settings);

            if (newName is not null) settings["ElementName"] = newName;
            settings["ConfigurationDataRoot"] = root;
            settings["SnapshotDataRoot"]      = root;
            settings["SwapFileDataRoot"]      = root;
            Run(scope, "ModifySystemSettings", p => p["SystemSettings"] = settings.GetText(TextFormat.WmiDtd20));

            // The last point where stopping leaves nothing behind.
            ct.ThrowIfCancellationRequested();
            step(ImportProgressRules.FinishStep);
            Run(scope, "RealizePlannedSystem", p => p["PlannedSystem"] = planned.Path.Path);
        }
        catch (Exception ex)
        {
            if (Remove(scope, planned)) throw;
            throw LeftBehind(ex);
        }
        return (vmId, name);
    }

    /// <summary>Removes a VM that did not get finished. Its files are not touched.</summary>
    private bool Remove(ManagementScope scope, ManagementObject vm)
    {
        try
        {
            Run(scope, "DestroySystem", p => p["AffectedSystem"] = vm.Path.Path);
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "The unfinished VM could not be removed");
            return false;
        }
    }

    private static VmTransferException LeftBehind(Exception why) =>
        new($"{why.Message} The unfinished VM could not be removed from Hyper-V.", why) { FilesInUse = true };

    private static ManagementObject ImportPlanned(
        ManagementScope scope, string definition, string checkpoints, bool newId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var result = Invoke(scope, "ImportSystemDefinition", p =>
        {
            p["SystemDefinitionFile"]        = definition;
            p["SnapshotFolder"]              = checkpoints;
            p["GenerateNewSystemIdentifier"] = newId;
        });
        Finish(scope, result, progress: null, CancellationToken.None);

        if (result["ImportedSystem"] is string { Length: > 0 } path) return Get(scope, path);
        using var job = Get(scope, (string)result["Job"]);
        return Related(job, "Msvm_PlannedComputerSystem", "Msvm_AffectedJobElement").FirstOrDefault()
            ?? throw new VmTransferException("Hyper-V read the VM but did not hand it back, so it was not imported.");
    }

    /// <summary>Points each disk at another file. The definition still names the paths the VM was exported from.</summary>
    /// <param name="place">The file for a disk entry, given the one it names now.</param>
    /// <param name="notes">Null for a checkpoint, whose drives are left alone.</param>
    private static void PointDisksAt(ManagementScope scope, ManagementObject settings,
        Func<ManagementObject, string, string> place, List<string>? notes)
    {
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            using (storage)
            {
                if (storage["HostResource"] is not string[] { Length: > 0 } files || string.IsNullOrEmpty(files[0])) continue;
                var file = files[0];
                if (IsHardDisk(storage))
                {
                    var here = place(storage, file);
                    if (string.Equals(here, file, StringComparison.OrdinalIgnoreCase)) continue;
                    storage["HostResource"] = new[] { here };
                    Run(scope, "ModifyResourceSettings", p => p["ResourceSettings"] = new[] { storage.GetText(TextFormat.WmiDtd20) });
                }
                else if (notes is not null && !File.Exists(file))
                {
                    Run(scope, "RemoveResourceSettings", p => p["ResourceSettings"] = new[] { storage.Path.Path });
                    notes.Add($"{Path.GetFileName(file)} is not on this PC, so the VM's drive is empty.");
                }
            }
    }

    /// <summary>Unplugs each network card from a switch this PC lacks; Hyper-V refuses the VM otherwise.</summary>
    private static void DropUnknownSwitches(ManagementScope scope, ManagementObject settings, List<string> notes)
    {
        var switches = new List<string>();
        foreach (var s in Query(scope, "SELECT Name FROM Msvm_VirtualEthernetSwitch"))
            using (s) switches.Add(s["Name"] as string ?? "");

        foreach (var connection in Related(settings, "Msvm_EthernetPortAllocationSettingData", Component))
            using (connection)
            {
                if (connection["HostResource"] is not string[] { Length: > 0 } target || string.IsNullOrEmpty(target[0])) continue;
                if (switches.Any(id => SwitchWmiHelpers.ConnectionTargetsSwitch(target, id))) continue;
                Run(scope, "RemoveResourceSettings", p => p["ResourceSettings"] = new[] { connection.Path.Path });
                notes.Add("A network adapter is not connected: this PC does not have its virtual switch"
                    + (connection["LastKnownSwitchName"] is string { Length: > 0 } name ? $" \"{name}\"." : "."));
            }
    }

    private static void ResetMacAddresses(ManagementScope scope, ManagementObject settings)
    {
        foreach (var kind in new[] { "Msvm_SyntheticEthernetPortSettingData", "Msvm_EmulatedEthernetPortSettingData" })
            foreach (var card in Related(settings, kind, Component))
                using (card)
                {
                    card["StaticMacAddress"] = false;
                    card["Address"]          = NoMacAddress;
                    Run(scope, "ModifyResourceSettings", p => p["ResourceSettings"] = new[] { card.GetText(TextFormat.WmiDtd20) });
                }
    }
}
