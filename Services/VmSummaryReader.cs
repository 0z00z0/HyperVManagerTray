using System.Management;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using static HyperVManagerTray.Services.HyperVWmi;

namespace HyperVManagerTray.Services;

/// <summary>Reads the hardware of every VM on the host. Never changes one.</summary>
public sealed class VmSummaryReader(ILogger log)
{
    /// <summary>By VM ID. BLOCKING. Never throws: what cannot be read is left out.</summary>
    public IReadOnlyDictionary<string, VmSummary> ReadAll()
    {
        var all = new Dictionary<string, VmSummary>(StringComparer.OrdinalIgnoreCase);
        Try("the VMs", () =>
        {
            var scope    = Connect();
            var switches = SwitchesOf(scope);
            foreach (var vm in AllVms(scope))
                using (vm)
                {
                    var id = HostIdentity.Bare(vm["Name"] as string);
                    if (id.Length > 0) all[id] = Read(scope, vm, id, switches);
                }
            Try("the addresses", () =>
            {
                foreach (var (id, address) in GuestAddresses(scope, [.. all.Keys])) all[id] = all[id] with { Address = address };
            });
        });
        return all;
    }

    /// <summary>One VM, without its address. BLOCKING. What cannot be read is left out.</summary>
    internal VmSummary Read(ManagementScope scope, ManagementObject vm) =>
        Read(scope, vm, HostIdentity.Bare(vm["Name"] as string), SwitchesOf(scope));

    private List<(string Id, string Name)> SwitchesOf(ManagementScope scope)
    {
        var switches = new List<(string Id, string Name)>();
        Try("the switches", () =>
        {
            foreach (var s in Query(scope, "SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch"))
                using (s) switches.Add((HostIdentity.Bare(s["Name"] as string), s["ElementName"] as string ?? ""));
        });
        return switches;
    }

    private VmSummary Read(ManagementScope scope, ManagementObject vm, string id, List<(string Id, string Name)> switches)
    {
        var summary = new VmSummary(id, StateOf(vm), 0, 0, false, 0, 0, 0, null, 0, 0, [], null);
        Try("a VM's hardware", () =>
        {
            using var settings = SettingsOf(vm);
            Try("a VM's processors", () =>
            {
                using var cpu = Related(settings, "Msvm_ProcessorSettingData", Component).First();
                summary = summary with { Processors = Convert.ToInt32(cpu["VirtualQuantity"]) };
            });
            Try("a VM's memory", () =>
            {
                using var memory = Related(settings, "Msvm_MemorySettingData", Component).First();
                long Bytes(string property) => Convert.ToInt64(memory[property]) << 20;   // reported in MB
                summary = summary with
                {
                    MemoryBytes   = Bytes("VirtualQuantity"), DynamicMemory = memory["DynamicMemoryEnabled"] is true,
                    MinimumMemory = Bytes("Reservation"),     MaximumMemory = Bytes("Limit"),
                };
            });
            Try("a VM's network adapters", () =>
            {
                int adapters = 0;
                foreach (var kind in new[] { "Msvm_SyntheticEthernetPortSettingData", "Msvm_EmulatedEthernetPortSettingData" })
                    foreach (var adapter in Related(settings, kind, Component))
                        using (adapter) adapters++;
                var connected = new List<string>();
                foreach (var connection in Related(settings, "Msvm_EthernetPortAllocationSettingData", Component))
                    using (connection)
                        connected.AddRange(switches.Where(s => SwitchWmiHelpers.ConnectionTargetsSwitch(connection["HostResource"] as string[], s.Id))
                            .Select(s => s.Name));
                summary = summary with { Adapters = adapters, Switches = [.. connected.Distinct()] };
            });
            Try("a VM's disks", () =>
            {
                var disks  = DiskFilesOf(settings);
                var chains = disks.Select(d => DiskChain(scope, d)).ToList();
                var sizes  = chains.SelectMany(c => c).Select(c => c.Path).Distinct(StringComparer.OrdinalIgnoreCase).Select(SizeOf).ToList();
                summary = summary with
                {
                    Disks        = disks.Count,
                    DiskBytes    = sizes.Contains(null) ? null : sizes.Sum(),
                    DiskCapacity = chains.All(c => c[0].Details is not null) ? chains.Sum(c => c[0].Details!.Capacity) : 0,
                };
            });
        });
        return summary;
    }

    private void Try(string what, Action read)
    {
        try { read(); }
        catch (Exception ex) { log.LogWarning(ex, "Hardware summary: {What} could not be read", what); }
    }
}
