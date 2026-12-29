using System.Diagnostics;
using System.Management;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Measures how much of a disk attached to this PC its volumes use. Only reads. BLOCKING.</summary>
internal static class AttachedDisk
{
    /// <summary>Used space on the disk behind <paramref name="image"/>, or why it is unknown. Windows takes a
    /// moment to find the volumes of a new disk, so it looks again until the answer is final.</summary>
    public static UsedSpace Measure(ManagementBaseObject image, CancellationToken ct)
    {
        var devices = Connect(@"root\cimv2");
        var storage = Connect(@"root\Microsoft\Windows\Storage");
        var clock   = Stopwatch.StartNew();
        while (true)
        {
            var space = Look(devices, storage, image);
            if (space.IsFinal(clock.Elapsed) || ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500))) return space;
        }
    }

    private static UsedSpace Look(ManagementScope devices, ManagementScope storage, ManagementBaseObject image)
    {
        try
        {
            return DiskNumber(devices, image) is { } number ? OfDisk(storage, number) : new(UsedSpaceState.NotFound);
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.Timedout) { return new(UsedSpaceState.NotFound); }
    }

    private static uint? DiskNumber(ManagementScope devices, ManagementBaseObject image)
    {
        foreach (var drive in Query(devices, $"SELECT Index FROM Win32_DiskDrive WHERE SCSIPort={image["PortNumber"]}"
            + $" AND SCSIBus={image["PathId"]} AND SCSITargetId={image["TargetId"]} AND SCSILogicalUnit={image["Lun"]}"))
            using (drive) return Convert.ToUInt32(drive["Index"]);
        return null;
    }

    private static UsedSpace OfDisk(ManagementScope storage, uint number)
    {
        foreach (var disk in Query(storage, $"SELECT IsOffline, PartitionStyle FROM MSFT_Disk WHERE Number={number}"))
            using (disk)
            {
                if (disk["IsOffline"] is true) return new(UsedSpaceState.Offline);
                if (disk["PartitionStyle"] is { } style && Convert.ToUInt16(style) == 0) return new(UsedSpaceState.NotInitialised);
            }

        var volumes = new List<UsedSpace>();
        foreach (var partition in Query(storage, $"SELECT AccessPaths, GptType, MbrType FROM MSFT_Partition WHERE DiskNumber={number}"))
            using (partition)
            {
                if (UsedSpace.HoldsNoFiles(partition["GptType"] as string,
                    partition["MbrType"] is { } type ? Convert.ToInt32(type) : null)) continue;
                var volume = (partition["AccessPaths"] as string[])?.FirstOrDefault(p => p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
                volumes.Add(volume is null ? new(UsedSpaceState.NoVolume)
                    : DestinationVolume.SpaceOf(volume, out int error) is { } space ? new(UsedSpaceState.Measured, space.Total - space.Free)
                    : UsedSpace.OfFailedRead(error));
            }
        return UsedSpace.OfDisk(volumes);
    }

    private static ManagementScope Connect(string path)
    {
        var scope = new ManagementScope(path, new ConnectionOptions());
        WmiLimits.ConnectBounded(scope);
        return scope;
    }

    private static List<ManagementBaseObject> Query(ManagementScope scope, string wql)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql),
            new System.Management.EnumerationOptions { Timeout = UsedSpace.Patience });
        using var results  = searcher.Get();
        return [.. results.Cast<ManagementBaseObject>()];
    }
}
