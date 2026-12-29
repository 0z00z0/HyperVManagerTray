namespace HyperVManagerTray.Helpers;

/// <summary>The hardware of one VM. Null, zero or empty is what Hyper-V did not say.</summary>
/// <param name="DiskBytes">What the disk files take on this PC.</param>
/// <param name="DiskCapacity">What the disks can hold.</param>
/// <param name="Switches">The virtual switches its network adapters are connected to.</param>
public sealed record VmSummary(string Id, string State, int Processors, long MemoryBytes, bool DynamicMemory,
    long MinimumMemory, long MaximumMemory, int Disks, long? DiskBytes, long DiskCapacity,
    int Adapters, IReadOnlyList<string> Switches, string? Address);

public enum SummaryIcon { State, Processor, Memory, Disk, Network, Address }

/// <param name="Note">Shown muted after the value; empty for none.</param>
/// <param name="Fraction">How full its meter is, or null for no meter.</param>
public sealed record SummaryItem(SummaryIcon Icon, string Value, string Note, string Tooltip, double? Fraction);

/// <summary>What the hardware line of a VM says. Pure, so it is testable.</summary>
public static class VmSummaryUi
{
    /// <summary>What Hyper-V stores as the maximum when none was set: 1048576 MB.</summary>
    public const long NoMaximum = 1L << 40;

    /// <param name="hostProcessors">Logical processors in this PC.</param>
    /// <param name="hostMemory">Bytes of memory in this PC.</param>
    public static IReadOnlyList<SummaryItem> Items(VmSummary vm, int hostProcessors, long hostMemory)
    {
        var items = new List<SummaryItem> { new(SummaryIcon.State, vm.State, "", "State", null) };

        if (vm.Processors > 0)
            items.Add(new(SummaryIcon.Processor, $"{vm.Processors}", "",
                $"Virtual processors: {vm.Processors}\nLogical processors in this PC: {hostProcessors}", Part(vm.Processors, hostProcessors)));
        if (vm.MemoryBytes > 0)
            items.Add(new(SummaryIcon.Memory, Size(vm.MemoryBytes), vm.DynamicMemory ? Range(vm.MinimumMemory, vm.MaximumMemory) : "",
                (vm.DynamicMemory
                    ? $"Dynamic memory\nAt start: {Size(vm.MemoryBytes)}\nMinimum: {Size(vm.MinimumMemory)}\nMaximum: "
                        + (vm.MaximumMemory >= NoMaximum ? "no limit" : Size(vm.MaximumMemory))
                    : $"Memory: {Size(vm.MemoryBytes)}") + $"\nMemory in this PC: {Size(hostMemory)}", Part(vm.MemoryBytes, hostMemory)));
        if (vm.Disks > 0)
            items.Add(new(SummaryIcon.Disk, vm.DiskBytes is { } bytes ? $"{vm.Disks} · {Size(bytes)}" : $"{vm.Disks} · –", "",
                $"Virtual disks: {vm.Disks}" + (vm.DiskBytes is { } used ? $"\nFile size: {Size(used)}" : "")
                    + (vm.DiskCapacity > 0 ? $"\nCapacity: {Size(vm.DiskCapacity)}" : ""),
                vm.DiskBytes is { } size ? Part(size, vm.DiskCapacity) : null));
        if (vm.Adapters > 0)
        {
            var switches = vm.Switches.Count > 0 ? string.Join(", ", vm.Switches) : "Not connected";
            items.Add(new(SummaryIcon.Network, $"{vm.Adapters} · {switches}", "",
                $"Network adapters: {vm.Adapters}\nVirtual switch: {switches}", null));
        }
        if (vm.Address is { Length: > 0 } address) items.Add(new(SummaryIcon.Address, address, "", "IP address", null));
        return items;
    }

    /// <summary>The limits of dynamic memory. A unit they share is said once.</summary>
    private static string Range(long minimum, long maximum)
    {
        var (from, to) = (Size(minimum), maximum >= NoMaximum ? "no limit" : Size(maximum));
        return (from[^2..] == to[^2..] ? from[..^3] : from) + "–" + to;
    }

    // Shorter than elsewhere, so the row has room: a decimal only where it says something.
    internal static string Size(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):#,0.#} GB" : $"{bytes / (double)(1L << 20):0} MB";

    /// <summary>The items as shown: the VM itself, then its network. A row with nothing in it is left out.</summary>
    public static IReadOnlyList<IReadOnlyList<SummaryItem>> Rows(IReadOnlyList<SummaryItem> items) =>
        [.. items.GroupBy(i => IsNetwork(i)).OrderBy(g => g.Key).Select(g => g.ToList())];

    public static bool IsNetwork(SummaryItem item) => item.Icon is SummaryIcon.Network or SummaryIcon.Address;

    private static double? Part(long value, long whole) => whole > 0 ? Math.Clamp((double)value / whole, 0, 1) : null;
}
