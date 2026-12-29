using System.Management;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using static HyperVManagerTray.Services.HyperVWmi;

namespace HyperVManagerTray.Services;

/// <summary>The Hyper-V side of <see cref="VmCloner"/>. BLOCKING.</summary>
public sealed partial class HyperVTransferHost
{
    private const string AssignedDevice  = "Msvm_PciExpressSettingData";
    private const string FibrePort       = "Msvm_SyntheticFcPortSettingData";
    private const string FibreConnection = "Msvm_FcPortAllocationSettingData";

    public string? DefaultFolder() => HyperVWmi.DefaultVmFolder(Connect());

    public IReadOnlyList<string> VmNames()
    {
        var names = new List<string>();
        foreach (var vm in AllVms(Connect()))
            using (vm) names.Add(vm["ElementName"] as string ?? "");
        return names;
    }

    public CloneSource ReadForClone(string vmId, VmSummaryReader summaries)
    {
        var scope = Connect();
        using var vm       = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        using var settings = SettingsOf(vm);

        bool tpm = false, shielded = false;
        foreach (var security in Related(settings, "Msvm_SecuritySettingData"))
            using (security)
            {
                tpm      |= security["TpmEnabled"] is true;
                shielded |= security["ShieldingRequested"] is true;
            }

        const ushort startAlways = 4;
        return new CloneSource(HostIdentity.Bare(vm["Name"] as string), vm["ElementName"] as string ?? "", StateOf(vm),
            summaries.Read(scope, vm), CloneDisksOf(scope, settings), UsesPhysicalDisk(settings), shielded,
            settings["GuestStateIsolationEnabled"] is true, tpm, Convert.ToUInt16(settings["AutomaticStartupAction"]) == startAlways,
            CountOf(Related(settings, AssignedDevice, Component)), CountOf(Related(settings, FibrePort, Component)));
    }

    private static List<CloneDisk> CloneDisksOf(ManagementScope scope, ManagementObject settings)
    {
        var disks = new List<CloneDisk>();
        foreach (var (storage, file) in DiskEntriesOf(settings))
            using (storage)
            {
                using var drive      = Get(scope, (string)storage["Parent"]);
                using var controller = Get(scope, (string)drive["Parent"]);
                var chain = DiskChain(scope, file);
                disks.Add(new CloneDisk(VmCloneRules.PlaceOf(storage["InstanceID"] as string ?? ""), file, chain,
                    Shared: storage["PersistentReservationsSupported"] is true || HasExtension(file, ".vhds")
                        || chain[0].Details?.Format == DiskDetails.VhdSet,
                    PersistentMemory: HasExtension(file, ".vhdpmem")
                        || (controller["ResourceSubType"] as string ?? "").Contains("Persistent Memory", StringComparison.OrdinalIgnoreCase)));
            }
        return disks;

        static bool HasExtension(string file, string extension) => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every storage entry that holds a virtual hard disk, by its type or by its file's name.</summary>
    private static List<(ManagementObject Storage, string File)> DiskEntriesOf(ManagementObject settings)
    {
        var entries = new List<(ManagementObject, string)>();
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            if (storage["HostResource"] is string[] { Length: > 0 } files && !string.IsNullOrEmpty(files[0])
                && (IsHardDisk(storage) || VmCloneRules.IsDiskFile(files[0]))) entries.Add((storage, files[0]));
            else storage.Dispose();
        return entries;
    }

    /// <summary>Exports the settings of a VM alone: no disks, no checkpoints and no saved state.</summary>
    public void ExportDefinition(string vmId, string folder, CancellationToken ct)
    {
        var scope = Connect();
        using var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        Export(scope, vm, folder, options =>
        {
            options["CopySnapshotConfiguration"] = (byte)1;   // none
            options["CopyVmRuntimeInformation"]  = false;
            options["CopyVmStorage"]             = false;
            // Without this Hyper-V puts a differencing disk on every disk of the source.
            options["DisableDifferentialOfIgnoredStorage"] = true;
        }, progress: null, ct);
    }

    public void CreateDisk(NewDisk disk, CancellationToken ct)
    {
        if (Path.Exists(disk.Path)) throw new VmTransferException($"{disk.Path} already exists. Nothing is overwritten.");
        var scope = Connect();
        using var kind = new ManagementClass(scope, new ManagementPath("Msvm_VirtualHardDiskSettingData"), null);
        using var made = kind.CreateInstance();
        made["Path"]               = disk.Path;
        made["Format"]             = (ushort)DiskDetails.Vhdx;
        made["Type"]               = (ushort)disk.Type;
        made["MaxInternalSize"]    = (ulong)disk.Capacity;
        made["BlockSize"]          = (uint)disk.BlockSize;
        made["LogicalSectorSize"]  = (uint)disk.LogicalSector;
        made["PhysicalSectorSize"] = (uint)disk.PhysicalSector;
        using var result = Invoke(scope, "CreateVirtualHardDisk",
            p => p["VirtualDiskSettingData"] = made.GetText(TextFormat.WmiDtd20), ImageService);
        Finish(scope, result, progress: null, ct);
    }

    /// <summary>Makes a VM of an exported definition, with the new disks in place of the source's.</summary>
    /// <param name="definition">What <see cref="ExportDefinition"/> wrote. Nothing in it is used afterwards.</param>
    /// <param name="folder">The new VM's own folder.</param>
    public ImportedVm RegisterClone(CloneSource source, string definition, string folder, string name,
        IReadOnlyList<NewDisk> disks, Action<string> step, CancellationToken ct)
    {
        var scope = Connect();
        var notes = new List<string>();
        var (id, _) = Define(scope, ExportedFiles.Locate(definition), folder, name, step, (planned, settings) =>
        {
            if (HostIdentity.Same(planned["Name"] as string, source.Id))
                throw new VmTransferException("Hyper-V did not give the new VM an ID of its own, so it was not created.");

            PointDisksAt(scope, settings, (storage, file) =>
                VmCloneRules.DiskFor(disks, storage["InstanceID"] as string ?? "", file)?.Path
                    ?? throw new VmTransferException($"No new disk matches {Path.GetFileName(file)}, so the VM was not created."), notes);
            RequireOnly(planned, disks);
            DropUnknownSwitches(scope, settings, notes);
            foreach (var kind in new[] { FibreConnection, FibrePort, AssignedDevice }) RemoveEach(scope, settings, kind);
            RemoveFileBootEntries(scope, settings);

            settings["BIOSGUID"] = Guid.NewGuid().ToString("B").ToUpperInvariant();
            foreach (var serial in new[] { "BIOSSerialNumber", "BaseBoardSerialNumber", "ChassisSerialNumber" })
                settings[serial] = NewSerial();
        }, ct);

        using var vm = FindVm(scope, id) ?? throw LeftBehind(new VmTransferException("Hyper-V does not show the new VM."));
        try
        {
            RequireOnly(vm, disks);
            using var settings = SettingsOf(vm);
            // The definition's folder is deleted next.
            foreach (var place in new[] { "ConfigurationDataRoot", "GuestStateDataRoot", "SnapshotDataRoot", "SuspendDataRoot", "SwapFileDataRoot" })
                if (settings[place] is string path && Path.IsPathFullyQualified(path) && VmStorageRules.IsInside(path, definition))
                    throw new VmTransferException("Hyper-V kept files of the new VM in a temporary folder, so the VM was removed again.");
            if (source.HasVirtualTpm) RenewKeyProtector(scope, settings, notes);
        }
        catch (Exception ex)
        {
            if (Remove(scope, vm)) throw;
            throw LeftBehind(ex);
        }
        return new ImportedVm(id, name, notes);
    }

    /// <summary>The copy starts out naming the source's own disks, so nothing goes on until every one is replaced.</summary>
    private static void RequireOnly(ManagementObject vm, IReadOnlyList<NewDisk> disks)
    {
        using var settings = SettingsOf(vm);
        var files = new List<string>();
        foreach (var (storage, file) in DiskEntriesOf(settings))
            using (storage) files.Add(file);
        if (!VmCloneRules.UsesOnly(files, disks))
            throw new VmTransferException("The new VM did not get exactly the new disks, so it was not created.");
    }

    private static void RemoveEach(ManagementScope scope, ManagementObject settings, string kind)
    {
        foreach (var device in Related(settings, kind, Component))
            using (device) Run(scope, "RemoveResourceSettings", p => p["ResourceSettings"] = new[] { device.Path.Path });
    }

    /// <summary>Removes the boot entries for files, which name a file on a disk that is empty now. One that stays does no harm.</summary>
    private void RemoveFileBootEntries(ManagementScope scope, ManagementObject settings)
    {
        const uint file = 3;
        if (settings["BootSourceOrder"] is not string[] { Length: > 0 } order) return;
        try
        {
            var kept = order.Where(path =>
            {
                using var entry = Get(scope, path);
                return Convert.ToUInt32(entry["BootSourceType"]) != file;
            }).ToArray();
            if (kept.Length == 0 || kept.Length == order.Length) return;
            settings["BootSourceOrder"] = kept;
            Run(scope, "ModifySystemSettings", p => p["SystemSettings"] = settings.GetText(TextFormat.WmiDtd20));
        }
        catch (Exception ex)
        {
            settings["BootSourceOrder"] = order;
            log.LogWarning(ex, "Clone: the boot entries for files could not be removed");
        }
    }

    /// <summary>Gives the VM's virtual TPM a key protector of its own. The source's works on this PC as well.</summary>
    private void RenewKeyProtector(ManagementScope scope, ManagementObject settings, List<string> notes)
    {
        try
        {
            var protector = NewKeyProtector();
            foreach (var security in Related(settings, "Msvm_SecuritySettingData"))
                using (security)
                    Run(scope, "SetKeyProtector", p =>
                    {
                        p["KeyProtector"]        = protector;
                        p["SecuritySettingData"] = security.GetText(TextFormat.WmiDtd20);
                    }, SecurityService);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Clone: the virtual TPM did not get a new key protector");
            notes.Add("Its virtual TPM uses the same key protector as the original.");
        }
    }

    /// <summary>A key protector opened by this PC's own certificates, as a new VM with a virtual TPM gets.</summary>
    private static byte[] NewKeyProtector()
    {
        const string method = "NewByGuardians";
        var scope = new ManagementScope(@"root\Microsoft\Windows\Hgs", new ConnectionOptions { EnablePrivileges = true });
        WmiLimits.ConnectBounded(scope);
        using var owner = Query(scope, "SELECT * FROM MSFT_HgsGuardian WHERE Name='UntrustedGuardian'").FirstOrDefault()
            ?? throw new VmTransferException("This PC has no local guardian.");
        using var kind       = new ManagementClass(scope, new ManagementPath("MSFT_HgsKeyProtector"), null);
        using var parameters = kind.GetMethodParameters(method);
        parameters["Owner"]              = owner;
        parameters["AllowUntrustedRoot"] = true;   // its certificates are signed by this PC
        parameters["AllowExpired"]       = true;
        using var result = kind.InvokeMethod(method, parameters, WmiLimits.Method());
        return (result["cmdletOutput"] as ManagementBaseObject)?["RawData"] as byte[]
            ?? throw new VmTransferException("Windows returned no key protector.");
    }

    // 26 digits in the groups Hyper-V itself uses.
    private static string NewSerial() =>
        string.Join('-', RandomNumberGenerator.GetString("0123456789", 26).Chunk(4).Select(digits => new string(digits)));
}
