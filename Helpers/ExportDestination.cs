namespace HyperVManagerTray.Helpers;

/// <summary>Which folders an export may be written to. The caller supplies what Windows says about a drive.</summary>
public static class ExportDestination
{
    /// <summary><c>MSFT_Disk.BusType</c> of a mounted VHD or VHDX file.</summary>
    private const int VirtualDiskBus = 15;

    /// <summary>What was typed or pasted as a path: without surrounding quotes, and with backslashes.</summary>
    public static string Normalise(string typed)
    {
        var path = typed.Trim().Trim('"').Trim();
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : path;
    }

    /// <summary>True for <c>\\server\share</c> and anything below it, false for a device path such as <c>\\?\C:\</c>.</summary>
    public static bool IsShare(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal)
        && path[2..].Split('\\') is [{ Length: > 0 } server, { Length: > 0 }, ..] && server is not ("?" or ".");

    /// <summary>Whether <paramref name="path"/> is written out far enough to be checked: a drive and its root, or a share.</summary>
    public static bool IsFullPath(string path) =>
        IsShare(path) || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    /// <summary>Why nothing can be exported to <paramref name="path"/>, or null when it can.</summary>
    /// <param name="driveType">The type of a drive root such as <c>C:\</c>.</param>
    /// <param name="volume">The volume that holds a path, which may be mounted in a folder, and its disk's bus
    /// type; null when the disk could not be read. Asked only for a path on a fixed drive.</param>
    public static string? Refusal(string path, Func<string, DriveType> driveType,
        Func<string, (DriveType Type, int? BusType)> volume)
    {
        if (path.Length == 0) return "Enter an export destination first.";
        if (IsShare(path)) return null;
        if (!IsFullPath(path))
            return @"The export destination must be a full path, such as C:\Exports or \\server\share\Exports.";

        var drive = path[..2];
        if (TypeRefusal(drive, driveType(path[..3])) is { } refusal) return refusal;
        var (type, busType) = volume(path);
        if (busType is null) return $"Windows did not say which disk holds {path}, so it cannot be used.";
        if (TypeRefusal(path, type) is { } mounted) return mounted;
        return busType == VirtualDiskBus ? $"{path} is on a virtual disk. Choose a physical disk." : null;
    }

    private static string? TypeRefusal(string where, DriveType type) => type switch
    {
        DriveType.Fixed => null,
        DriveType.Network => $@"{where} is a mapped network drive, which exists only in one logon session. Hyper-V cannot see it. Use the \\server\share path.",
        // A drive the signed-in user mapped looks like this to an elevated app.
        DriveType.NoRootDirectory => $@"{where} does not exist for this app. If it is a mapped network drive, use the \\server\share path.",
        DriveType.Removable => $"{where} is a removable drive. Choose a fixed disk.",
        DriveType.Ram => $"{where} is a RAM drive. Choose a fixed disk.",
        _ => $"{where} is not a fixed disk.",
    };

    /// <summary>What a share needs before Hyper-V can write to it; empty for any other destination.</summary>
    public static IReadOnlyList<string> Prerequisites(string path, string pcName) => !IsShare(path) ? [] :
    [
        $"This PC's computer account ({pcName}$) and the signed-in user both need write access.",
        "Both need share permission Change and NTFS permission Modify on the destination folder.",
        "A computer account needs a domain. On a workgroup PC, export to a local disk.",
        "Mapped network drives cannot be used.",
        "An export to Proxmox needs access for the signed-in user only.",
    ];
}
