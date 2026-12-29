using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Asks Windows what <see cref="ExportDestination"/> needs to know about a folder. Never opens a share.</summary>
internal static class DestinationVolume
{
    private const string Namespace = @"root\Microsoft\Windows\Storage";

    /// <summary>Why nothing can be exported to <paramref name="path"/>, or null when it can. BLOCKING. Never throws.</summary>
    public static string? Refusal(string path, ILogger log) =>
        ExportDestination.Refusal(path, root => new DriveInfo(root).DriveType, p => Read(p, log));

    private static (DriveType, int?) Read(string path, ILogger log)
    {
        try
        {
            // The mount point, which is a folder when the volume has no drive letter. The path need not exist.
            var root = new StringBuilder(path.Length + 260);
            var name = new StringBuilder(64);
            if (!GetVolumePathNameW(path, root, root.Capacity)
                || !GetVolumeNameForVolumeMountPointW(root.ToString(), name, name.Capacity))
                throw new System.ComponentModel.Win32Exception();
            return ((DriveType)GetDriveTypeW(root.ToString()), BusType(name.ToString()));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Export destination: the disk behind the folder could not be read");
            return (DriveType.Unknown, null);
        }
    }

    /// <summary>Free space on the volume that holds <paramref name="path"/>, which need not exist; null when unread.</summary>
    public static long? FreeBytes(string path)
    {
        var root = new StringBuilder(path.Length + 260);
        return GetVolumePathNameW(path, root, root.Capacity) ? SpaceOf(root.ToString(), out _)?.Free : null;
    }

    /// <summary>The size and free space of a volume, by its root; null when it cannot be read, with the Windows error code.</summary>
    public static (long Total, long Free)? SpaceOf(string volumeRoot, out int error)
    {
        bool read = GetDiskFreeSpaceExW(volumeRoot, out _, out var total, out var free);
        error = read ? 0 : Marshal.GetLastPInvokeError();
        return read ? (total, free) : null;
    }

    private static int? BusType(string volumeName)
    {
        var scope = new ManagementScope(Namespace, new ConnectionOptions());
        WmiLimits.ConnectBounded(scope);
        foreach (var partition in Query(scope, "SELECT DiskNumber, AccessPaths FROM MSFT_Partition"))
            using (partition)
            {
                if (partition["AccessPaths"] is not string[] paths
                    || !paths.Contains(volumeName, StringComparer.OrdinalIgnoreCase)) continue;
                foreach (var disk in Query(scope, $"SELECT BusType FROM MSFT_Disk WHERE Number = {(uint)partition["DiskNumber"]}"))
                    using (disk) return (ushort)disk["BusType"];
            }
        throw new InvalidOperationException("No disk holds the volume");
    }

    private static IEnumerable<ManagementBaseObject> Query(ManagementScope scope, string wql)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql), WmiLimits.Enumeration());
        using var results  = searcher.Get();
        foreach (var o in results) yield return o;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string fileName, StringBuilder volumePathName, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out long available, out long total, out long free);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string root);
}
