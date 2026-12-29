using System.Management;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Measures how much of a disk attached to this PC its volumes use. Only reads. BLOCKING.</summary>
internal static class AttachedDisk
{
    // Holds no file system, so it is no reason to call the disk unreadable.
    private const string ReservedPartition = "{e3c9e316-0b5c-4db8-817d-f92df00215ae}";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>Used space on the disk at a SCSI address, or null when a volume cannot be read: an encrypted one,
    /// or a file system Windows does not know. Windows takes a moment to find the volumes of a new disk.</summary>
    public static long? UsedBytes(ManagementBaseObject image, CancellationToken ct)
    {
        for (var until = DateTime.UtcNow + Patience; DateTime.UtcNow < until;)
        {
            if (DiskNumber(image) is { } number && UsedBytes(number) is { } used) return used;
            if (ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500))) return null;
        }
        return null;
    }

    private static uint? DiskNumber(ManagementBaseObject image)
    {
        foreach (var drive in Query(@"root\cimv2", $"SELECT Index FROM Win32_DiskDrive WHERE SCSIPort={image["PortNumber"]}"
            + $" AND SCSIBus={image["PathId"]} AND SCSITargetId={image["TargetId"]} AND SCSILogicalUnit={image["Lun"]}"))
            using (drive) return Convert.ToUInt32(drive["Index"]);
        return null;
    }

    private static long? UsedBytes(uint diskNumber)
    {
        long used  = 0;
        bool found = false;
        foreach (var partition in Query(@"root\Microsoft\Windows\Storage",
            $"SELECT AccessPaths, GptType FROM MSFT_Partition WHERE DiskNumber={diskNumber}"))
            using (partition)
            {
                if (string.Equals(partition["GptType"] as string, ReservedPartition, StringComparison.OrdinalIgnoreCase)) continue;
                var volume = (partition["AccessPaths"] as string[])?.FirstOrDefault(p => p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
                if (volume is null || DestinationVolume.SpaceOf(volume) is not { } space) return null;
                used += space.Total - space.Free;
                found = true;
            }
        return found ? used : null;
    }

    private static List<ManagementBaseObject> Query(string scopePath, string wql)
    {
        var scope = new ManagementScope(scopePath, new ConnectionOptions());
        WmiLimits.ConnectBounded(scope);
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql), WmiLimits.Enumeration());
        using var results  = searcher.Get();
        return [.. results.Cast<ManagementBaseObject>()];
    }
}
