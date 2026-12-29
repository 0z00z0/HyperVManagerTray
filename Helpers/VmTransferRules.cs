namespace HyperVManagerTray.Helpers;

/// <summary>A refusal or failure of an export or import, worded for the person who asked for it.</summary>
public sealed class VmTransferException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What may be exported, and what the export and import dialogs say. Pure, so it is testable.</summary>
public static class VmTransferRules
{
    /// <summary>Why a VM in <paramref name="state"/>, as <see cref="WmiVmMapper.MapState"/> names it, cannot
    /// be exported; null when it can. Hyper-V itself accepts a running VM, so nothing else stops one.</summary>
    public static string? ExportRefusal(string vmName, string state) => state switch
    {
        "Off" or "Saved" => null,
        "Unknown" => $"The state of {vmName} could not be read.",
        _ => $"{vmName} is not stopped ({state}). Shut it down or save it first.",
    };

    /// <summary><paramref name="vmName"/> as a folder name: characters Windows does not allow become a dash.</summary>
    public static string FolderName(string vmName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string([.. vmName.Select(c => invalid.Contains(c) ? '-' : c)]).Trim().TrimEnd('.');
        return name.Length == 0 ? "Virtual machine" : name;
    }

    /// <summary>A path in <paramref name="parent"/> that nothing uses yet.</summary>
    public static string UnusedFolder(string parent, string vmName)
    {
        var first = Path.Combine(parent, FolderName(vmName));
        var path  = first;
        for (int n = 2; Path.Exists(path); n++) path = $"{first} ({n})";
        return path;
    }

    public const string ExportPasswordText =
        "Needed to import the VM. It cannot be recovered.";

    /// <summary>Why the list of VMs is empty, or null when it is not.</summary>
    public static string? EmptyListReason(bool enabled, bool readable, int vms) =>
        !enabled ? "Hyper-V is not enabled on this PC."
        : !readable ? NotAnswering
        : vms == 0 ? "There are no VMs on this PC." : null;

    public const string NotAnswering =
        "Hyper-V does not answer. Restart Windows, or start the service Hyper-V Virtual Machine Management.";

    public const string EnableHyperVPrompt =
        "Hyper-V is not enabled on this PC. Enable it now? Windows has to be restarted afterwards.";

    public const string RestartNeeded =
        "Hyper-V is enabled. Restart Windows to finish.";

    public static string ManagePrompt(string vmName) =>
        $"{vmName} is imported. Add it to the managed VMs?";

    /// <summary>What to say instead of Hyper-V's own text when a network folder denied an export; null for any
    /// other failure. Hyper-V writes the files itself, with the PC's account rather than the user's.</summary>
    public static string? ShareAccessRefusal(string folder, string hyperVError, string pcName) =>
        IsNetworkPath(folder) && hyperVError.Contains("0x80070005", StringComparison.OrdinalIgnoreCase)
            ? "Hyper-V writes with this PC's computer account, which the share denies.\n"
            + $"Grant {pcName}$ share permission Change and NTFS permission Modify on the destination folder.\n"
            + "Computer accounts need a domain; a workgroup PC must export to a local disk."
            : null;

    private static bool IsNetworkPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(path).DriveType == DriveType.Network;
}
