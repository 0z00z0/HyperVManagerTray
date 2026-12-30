using System.Management;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>The WMI calls that the Hyper-V hosts share. BLOCKING.</summary>
internal static class HyperVWmi
{
    public const string Component = "Msvm_VirtualSystemSettingDataComponent";

    private const string ManagementService = "Msvm_VirtualSystemManagementService";
    public  const string ImageService      = "Msvm_ImageManagementService";
    public  const string SecurityService   = "Msvm_SecurityService";

    public static bool IsHardDisk(ManagementBaseObject storage) =>
        (storage["ResourceSubType"] as string ?? "").Contains("Virtual Hard Disk", StringComparison.OrdinalIgnoreCase);

    public static bool IsPhysicalDisk(ManagementBaseObject drive) =>
        (drive["ResourceSubType"] as string ?? "").Contains("Physical Disk Drive", StringComparison.OrdinalIgnoreCase);

    public static bool UsesPhysicalDisk(ManagementObject settings)
    {
        bool found = false;
        foreach (var drive in Related(settings, "Msvm_ResourceAllocationSettingData", Component))
            using (drive) found |= IsPhysicalDisk(drive);
        return found;
    }

    public static string StateOf(ManagementObject vm) => WmiVmMapper.MapState(Convert.ToUInt16(vm["EnabledState"]));

    public static List<ManagementObject> CheckpointsOf(ManagementObject vm) =>
        Related(vm, "Msvm_VirtualSystemSettingData", "Msvm_SnapshotOfVirtualSystem");

    /// <summary>The virtual hard disk files that <paramref name="settings"/>, of a VM or a checkpoint, uses.</summary>
    public static List<string> DiskFilesOf(ManagementObject settings)
    {
        var files = new List<string>();
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            using (storage)
                if (IsHardDisk(storage) && storage["HostResource"] is string[] { Length: > 0 } file && !string.IsNullOrEmpty(file[0]))
                    files.Add(file[0]);
        return files;
    }

    /// <summary>Makes a storage entry use another disk file.</summary>
    public static void PointDiskAt(ManagementScope scope, ManagementObject storage, string file)
    {
        storage["HostResource"] = new[] { file };
        Run(scope, "ModifyResourceSettings", p => p["ResourceSettings"] = new[] { storage.GetText(TextFormat.WmiDtd20) });
    }

    public static IEnumerable<ManagementObject> AllVms(ManagementScope scope) =>
        Query(scope, "SELECT * FROM Msvm_ComputerSystem WHERE Caption='Virtual Machine'");

    /// <summary>The disk file, the one it depends on, and so on. Details are null for a file that could not be
    /// read, where the list ends.</summary>
    public static List<(string Path, DiskDetails? Details)> DiskChain(ManagementScope scope, string file)
    {
        var chain = new List<(string Path, DiskDetails? Details)>();
        for (string? next = file; next is not null && !chain.Any(c => string.Equals(c.Path, next, StringComparison.OrdinalIgnoreCase));)
        {
            DiskDetails? details = null;
            try { details = ReadDisk(scope, next); }
            catch (Exception ex) when (ex is VmTransferException or ManagementException or System.Xml.XmlException) { }
            chain.Add((next, details));
            next = details?.Parent;
        }
        return chain;
    }

    /// <summary>The IPv4 address each guest reports, by VM ID.</summary>
    public static Dictionary<string, string> GuestAddresses(ManagementScope scope, IReadOnlyCollection<string> vmIds)
    {
        var addresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in Query(scope, "SELECT InstanceID, IPAddresses FROM Msvm_GuestNetworkAdapterConfiguration"))
            using (o)
                if (o["IPAddresses"] is string[] reported
                    && reported.FirstOrDefault(a => a.Contains('.') && !a.Contains(':')) is { } ipv4
                    && HostIdentity.VmIdIn(o["InstanceID"] as string ?? "", vmIds) is { } id)
                    addresses.TryAdd(id, ipv4);
        return addresses;
    }

    public static long? SizeOf(string path)
    {
        try { return new FileInfo(path) is { Exists: true } file ? file.Length : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The folder Hyper-V keeps new VMs in, or null when it does not say.</summary>
    public static string? DefaultVmFolder(ManagementScope scope)
    {
        foreach (var settings in Query(scope, "SELECT DefaultExternalDataRoot FROM Msvm_VirtualSystemManagementServiceSettingData"))
            using (settings)
                if (settings["DefaultExternalDataRoot"] is string { Length: > 0 } root) return root;
        return null;
    }

    /// <exception cref="VmTransferException">Hyper-V could not read the file.</exception>
    public static DiskDetails ReadDisk(ManagementScope scope, string file)
    {
        using var result = Invoke(scope, "GetVirtualHardDiskSettingData", p => p["Path"] = file, ImageService);
        Finish(scope, result, progress: null, CancellationToken.None);

        var values = System.Xml.Linq.XDocument.Parse((string)result["SettingData"]).Descendants("PROPERTY")
            .ToLookup(p => (string?)p.Attribute("NAME") ?? "", p => p.Value.Trim());
        string Value(string name) => values[name].FirstOrDefault() ?? "";
        long Number(string name) => long.TryParse(Value(name), System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
        return new DiskDetails(file, (int)Number("Format"), (int)Number("Type"),
            Value("ParentPath") is { Length: > 0 } parent ? parent : null, Number("MaxInternalSize"))
        {
            BlockSize = Number("BlockSize"), LogicalSector = (int)Number("LogicalSectorSize"), PhysicalSector = (int)Number("PhysicalSectorSize"),
        };
    }

    /// <summary>Asks the operating system in the VM to shut down, without forcing it.</summary>
    /// <returns>Hyper-V's answer, or null when the guest cannot be asked.</returns>
    public static uint? RequestGuestShutdown(ManagementScope scope, string vmId)
    {
        using var component = Query(scope, $"SELECT * FROM Msvm_ShutdownComponent WHERE SystemName='{vmId}'").FirstOrDefault();
        if (component is null) return null;
        using var parameters = component.GetMethodParameters("InitiateShutdown");
        parameters["Force"]  = false;
        parameters["Reason"] = "Requested from Hyper-V Manager Tray";
        using var result = component.InvokeMethod("InitiateShutdown", parameters, WmiLimits.Method());
        return Convert.ToUInt32(result["ReturnValue"]);
    }

    public static ManagementScope Connect()
    {
        var scope = new ManagementScope(@"root\virtualization\v2", new ConnectionOptions { EnablePrivileges = true });
        WmiLimits.ConnectBounded(scope);
        return scope;
    }

    public static IEnumerable<ManagementObject> Query(ManagementScope scope, string wql)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql), WmiLimits.Enumeration());
        using var results  = searcher.Get();
        foreach (ManagementObject o in results) yield return o;
    }

    public static List<ManagementObject> Related(ManagementObject from, string kind, string? association = null)
    {
        using var results = from.GetRelated(kind, association, null, null, null, null, false, null);
        return [.. results.Cast<ManagementObject>()];
    }

    public static ManagementObject SettingsOf(ManagementObject vm) =>
        Related(vm, "Msvm_VirtualSystemSettingData", "Msvm_SettingsDefineState").FirstOrDefault()
            ?? throw new VmTransferException("Hyper-V did not return the VM's settings.");

    public static ManagementObject? FindVm(ManagementScope scope, string vmId) =>
        Guid.TryParse(HostIdentity.Bare(vmId), out var id)
            ? Query(scope, $"SELECT * FROM Msvm_ComputerSystem WHERE Caption='Virtual Machine' AND Name='{id.ToString("D").ToUpperInvariant()}'").FirstOrDefault()
            : null;

    public static ManagementObject Get(ManagementScope scope, string path) =>
        new(scope, new ManagementPath(path), WmiLimits.Get());

    public static ManagementBaseObject Invoke(ManagementScope scope, string method, Action<ManagementBaseObject> set,
        string service = ManagementService)
    {
        using var target     = Query(scope, $"SELECT * FROM {service}").First();
        using var parameters = target.GetMethodParameters(method);
        set(parameters);
        return target.InvokeMethod(method, parameters, WmiLimits.Method());
    }

    public static void Run(ManagementScope scope, string method, Action<ManagementBaseObject> set,
        string service = ManagementService)
    {
        using var result = Invoke(scope, method, set, service);
        Finish(scope, result, progress: null, CancellationToken.None);
    }

    /// <summary>Waits for the job behind <paramref name="result"/>, however long it takes. A cancel asks
    /// Hyper-V to end the job and still waits for it, so nothing is being written once this returns.</summary>
    /// <returns>Hyper-V's warning when it finished with one, else null.</returns>
    public static string? Finish(ManagementScope scope, ManagementBaseObject result, IProgress<int>? progress, CancellationToken ct)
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
