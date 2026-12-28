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
        "Unknown" => $"The state of {vmName} could not be read, so it was not exported.",
        _ => $"{vmName} is not stopped (its state is {state}). Shut it down or save it first, then export it "
           + "again. The app never stops a VM for an export.",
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
        "This VM has a virtual TPM. Two certificates on this PC open it, and the VM does not start on another "
      + "PC without them. They are saved beside the exported VM, protected by the password chosen here.\n\n"
      + "The password is not stored anywhere and cannot be recovered. Keep the export as safe as the VM's own "
      + "disk: the certificates open the virtual TPM of every VM made on this PC.";

    /// <summary>Why the list of VMs is empty, or null when it is not.</summary>
    public static string? EmptyListReason(bool enabled, bool readable, int vms) =>
        !enabled ? "Hyper-V is not enabled on this PC, so there are no VMs to export. Import offers to enable it."
        : !readable ? NotAnswering
        : vms == 0 ? "There are no VMs on this PC." : null;

    public const string NotAnswering =
        "Hyper-V does not answer. If it was just enabled, restart Windows first. Otherwise check that the "
      + "service Hyper-V Virtual Machine Management is running.";

    public const string EnableHyperVPrompt =
        "Hyper-V is not enabled on this PC, so no VM can be imported yet.\n\n"
      + "Enable it now? Windows has to be restarted afterwards.";

    public const string RestartNeeded =
        "Hyper-V is enabled. Restart Windows to finish, then choose Import again.";

    public static string ManagePrompt(string vmName) =>
        $"{vmName} is imported.\n\nStart managing it? The app then reconnects its network adapter when the host "
      + "network changes.";
}
