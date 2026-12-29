using System.Management;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Exports and registers VMs through <c>Msvm_VirtualSystemManagementService</c>. BLOCKING. An import
/// is a planned VM first, which cannot start: it is corrected for this PC, then made real or removed.</summary>
public sealed class HyperVTransferHost(ILogger log) : IVmTransferHost
{
    private const string Component = "Msvm_VirtualSystemSettingDataComponent";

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
                if ((drive["ResourceSubType"] as string ?? "").Contains("Physical Disk Drive", StringComparison.OrdinalIgnoreCase))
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
        const string differencing = "4";
        using var service    = Query(scope, "SELECT * FROM Msvm_ImageManagementService").First();
        using var parameters = service.GetMethodParameters("GetVirtualHardDiskSettingData");
        parameters["Path"] = file;
        using var result = service.InvokeMethod("GetVirtualHardDiskSettingData", parameters, WmiLimits.Method());
        Finish(scope, result, progress: null, CancellationToken.None);

        var type = System.Xml.Linq.XDocument.Parse((string)result["SettingData"]).Descendants("PROPERTY")
            .FirstOrDefault(p => (string?)p.Attribute("NAME") == "Type")?.Value.Trim();
        if (type == differencing)
            throw new VmTransferException($"The disk {Path.GetFileName(file)} depends on another disk file, so it is not complete on its own. Merge it in Hyper-V Manager first.");
    }

    public bool VmExists(string vmId)
    {
        using var vm = FindVm(Connect(), vmId);
        return vm is not null;
    }

    public string DefaultVmFolder()
    {
        foreach (var settings in Query(Connect(), "SELECT DefaultExternalDataRoot FROM Msvm_VirtualSystemManagementServiceSettingData"))
            using (settings)
                if (settings["DefaultExternalDataRoot"] is string { Length: > 0 } root) return root;
        throw new VmTransferException("Hyper-V did not say where it keeps new VMs, so nothing was imported.");
    }

    public string? ExportVm(string vmId, string folder, IProgress<int> progress, CancellationToken ct)
    {
        var scope = Connect();
        using var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");

        using var kind    = new ManagementClass(scope, new ManagementPath("Msvm_VirtualSystemExportSettingData"), null);
        using var options = kind.CreateInstance();
        options["CopySnapshotConfiguration"]  = (byte)0;   // every checkpoint
        options["CopyVmRuntimeInformation"]   = true;
        options["CopyVmStorage"]              = true;
        options["CreateVmExportSubdirectory"] = true;

        using var result = Invoke(scope, "ExportSystemDefinition", p =>
        {
            p["ComputerSystem"]    = vm.Path.Path;
            p["ExportDirectory"]   = folder;
            p["ExportSettingData"] = options.GetText(TextFormat.WmiDtd20);
        });
        return Finish(scope, result, progress, ct);
    }

    public ImportedVm Register(string folder, string? newName, CancellationToken ct)
    {
        var scope       = Connect();
        var root        = ExportedFiles.Locate(folder);
        var checkpoints = Path.Combine(root, ExportedFiles.Checkpoints);
        var notes       = new List<string>();

        using var planned = ImportPlanned(scope, ExportedFiles.DefinitionIn(root),
            Directory.Exists(checkpoints) ? checkpoints : root, newId: newName is not null, ct);
        var vmId = HostIdentity.Bare(planned["Name"] as string);
        var name = newName ?? planned["ElementName"] as string ?? "";
        try
        {
            using var settings = SettingsOf(planned);
            PointDisksAt(scope, settings, Path.Combine(root, ExportedFiles.Disks), notes);
            foreach (var checkpoint in Related(planned, "Msvm_VirtualSystemSettingData", "Msvm_SnapshotOfVirtualSystem"))
                using (checkpoint) PointDisksAt(scope, checkpoint, Path.Combine(root, ExportedFiles.Disks), notes: null);
            DropUnknownSwitches(scope, settings, notes);
            if (newName is not null) ResetMacAddresses(scope, settings);

            if (newName is not null) settings["ElementName"] = newName;
            settings["ConfigurationDataRoot"] = root;
            settings["SnapshotDataRoot"]      = root;
            settings["SwapFileDataRoot"]      = root;
            Run(scope, "ModifySystemSettings", p => p["SystemSettings"] = settings.GetText(TextFormat.WmiDtd20));

            // The last point where stopping leaves nothing behind.
            ct.ThrowIfCancellationRequested();
            Run(scope, "RealizePlannedSystem", p => p["PlannedSystem"] = planned.Path.Path);
        }
        catch
        {
            try { Run(scope, "DestroySystem", p => p["AffectedSystem"] = planned.Path.Path); }
            catch (Exception ex) { log.LogWarning(ex, "Import: the unfinished VM could not be removed"); }
            throw;
        }

        // No throwing past this point: a failure makes the caller delete the registered VM's files.
        return new ImportedVm(vmId, name, notes);
    }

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

    /// <summary>Points each disk at its file in the export. The definition still names the old PC's paths.</summary>
    /// <param name="notes">Null for a checkpoint, whose drives are left alone.</param>
    private static void PointDisksAt(ManagementScope scope, ManagementObject settings, string disks, List<string>? notes)
    {
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            using (storage)
            {
                if (storage["HostResource"] is not string[] { Length: > 0 } files || string.IsNullOrEmpty(files[0])) continue;
                var file = files[0];
                if (IsHardDisk(storage))
                {
                    var here = Path.Combine(disks, Path.GetFileName(file));
                    if (!File.Exists(here))
                        throw new VmTransferException($"The disk {Path.GetFileName(file)} is missing from the export, so the VM was not imported.");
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

    internal static bool IsHardDisk(ManagementBaseObject storage) =>
        (storage["ResourceSubType"] as string ?? "").Contains("Virtual Hard Disk", StringComparison.OrdinalIgnoreCase);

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

    // ── WMI plumbing ─────────────────────────────────────────────────────────────

    private static ManagementScope Connect()
    {
        var scope = new ManagementScope(@"root\virtualization\v2", new ConnectionOptions { EnablePrivileges = true });
        WmiLimits.ConnectBounded(scope);
        return scope;
    }

    private static IEnumerable<ManagementObject> Query(ManagementScope scope, string wql)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql), WmiLimits.Enumeration());
        using var results  = searcher.Get();
        foreach (ManagementObject o in results) yield return o;
    }

    private static List<ManagementObject> Related(ManagementObject from, string kind, string? association = null)
    {
        using var results = from.GetRelated(kind, association, null, null, null, null, false, null);
        return [.. results.Cast<ManagementObject>()];
    }

    private static ManagementObject SettingsOf(ManagementObject vm) =>
        Related(vm, "Msvm_VirtualSystemSettingData", "Msvm_SettingsDefineState").FirstOrDefault()
            ?? throw new VmTransferException("Hyper-V did not return the VM's settings.");

    private static ManagementObject? FindVm(ManagementScope scope, string vmId) =>
        Guid.TryParse(HostIdentity.Bare(vmId), out var id)
            ? Query(scope, $"SELECT * FROM Msvm_ComputerSystem WHERE Caption='Virtual Machine' AND Name='{id.ToString("D").ToUpperInvariant()}'").FirstOrDefault()
            : null;

    private static ManagementObject Get(ManagementScope scope, string path) =>
        new(scope, new ManagementPath(path), WmiLimits.Get());

    private static ManagementBaseObject Invoke(ManagementScope scope, string method, Action<ManagementBaseObject> set)
    {
        using var service    = Query(scope, "SELECT * FROM Msvm_VirtualSystemManagementService").First();
        using var parameters = service.GetMethodParameters(method);
        set(parameters);
        return service.InvokeMethod(method, parameters, WmiLimits.Method());
    }

    private static void Run(ManagementScope scope, string method, Action<ManagementBaseObject> set)
    {
        using var result = Invoke(scope, method, set);
        Finish(scope, result, progress: null, CancellationToken.None);
    }

    /// <summary>Waits for the job behind <paramref name="result"/>, however long it takes. A cancel asks
    /// Hyper-V to end the job and still waits for it, so nothing is being written once this returns.</summary>
    /// <returns>Hyper-V's warning when it finished with one, else null.</returns>
    private static string? Finish(ManagementScope scope, ManagementBaseObject result, IProgress<int>? progress, CancellationToken ct)
    {
        const uint started = 4096;
        uint code = Convert.ToUInt32(result["ReturnValue"]);
        if (code == 0) return null;
        if (code != started) throw new VmTransferException($"Hyper-V refused the request (code {code}).");

        using var job = Get(scope, (string)result["Job"]);
        bool cancelSent = false;
        while (true)
        {
            job.Get();
            switch (Convert.ToUInt16(job["JobState"]))
            {
                case 7:                      // Completed
                    return null;
                case 32768:                  // Completed with warnings
                    return job["ErrorDescription"] as string is { Length: > 0 } warning ? warning : "no reason given";
                case 8 or 9 or 10:           // Terminated, killed, exception
                    ct.ThrowIfCancellationRequested();
                    throw new VmTransferException(job["ErrorDescription"] as string is { Length: > 0 } why
                        ? $"Hyper-V reported: {why}" : "Hyper-V stopped the operation without giving a reason.");
            }
            progress?.Report(Math.Min(100, (int)Convert.ToUInt16(job["PercentComplete"])));
            if (ct.IsCancellationRequested && !cancelSent)
            {
                cancelSent = true;
                using var request = job.GetMethodParameters("RequestStateChange");
                request["RequestedState"] = (ushort)4;   // Terminate
                using var _ = job.InvokeMethod("RequestStateChange", request, WmiLimits.Method());
            }
            Thread.Sleep(500);
        }
    }
}
