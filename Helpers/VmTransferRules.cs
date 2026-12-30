using HyperVManagerTray.Models;

namespace HyperVManagerTray.Helpers;

/// <summary>A refusal or failure of an export or import, worded for the person who asked for it.</summary>
public sealed class VmTransferException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Hyper-V still has the unfinished VM, so its files must stay.</summary>
    public bool FilesInUse { get; init; }
}

/// <summary>What may be exported, and what the export and import dialogs say. Pure, so it is testable.</summary>
public static class VmTransferRules
{
    /// <summary>Why a VM in <paramref name="state"/>, as <see cref="WmiVmMapper.MapState"/> names it, cannot
    /// be exported; null when it can. Only a VM that is off can be exported: a saved VM keeps its memory on disk.</summary>
    public static string? ExportRefusal(string vmName, string state) => OffRefusal(vmName, state, "exported");

    /// <param name="done">What needs the VM off, such as "exported".</param>
    internal static string? OffRefusal(string vmName, string state, string done) => state switch
    {
        "Off" => null,
        "Unknown" => $"The state of {vmName} could not be read, so it was not {done}.",
        "Saved" => $"{vmName} is saved and cannot be {done}. Start it, then shut it down fully.",
        _ => $"{vmName} is not shut down (its state is {state}) and cannot be {done}. Shut it down first.",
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

    /// <summary>Short statements as a list, one line each.</summary>
    public static string Bullets(params IEnumerable<string> lines) => string.Join('\n', lines.Select(line => "• " + line));

    public const string AdvancedText = "Every VM on this PC, managed or not.";

    public static readonly string AdvancedHelpText = Bullets(
        "Export copies a VM for Hyper-V on another PC or for a Proxmox server.",
        "Files shows where a VM is kept and moves it on this PC.",
        "Compact shrinks the disk files of a VM.",
        "Clone empty creates a VM with the same hardware and empty disks.",
        "Rename changes the name of a VM in any state.",
        "Export and Clone empty need the VM shut down, not saved.",
        "The app never stops a VM without asking.");

    public static readonly string PlatformHelpText = Bullets(
        "Hyper-V: a complete copy of the VM, for Import on another PC.",
        "Proxmox: the disks and a script that creates the VM there.",
        "Instructions to follow are saved with a Proxmox export.",
        "Hyper-V needs the VM shut down.",
        "Proxmox needs the VM shut down, with no checkpoints.");

    public static readonly string DestinationText = Bullets(
        "The VM gets its own folder there.",
        @"A fixed physical disk, or a network path such as \\server\share.",
        "Kept until Settings closes.");

    public static readonly string ImportText = Bullets(
        "Choose the folder an export created.",
        "The VM is added to this PC and is not started.");

    public static readonly string ImportDialogHelpText = Bullets(
        "A copy goes to the default folder or to another folder.",
        "Files used where they are stay in the export folder.",
        "Another folder can be made the default for new VMs.",
        "Only the VM folder changes, not the one for disks.");

    /// <summary>The folder to make Hyper-V's default for new VMs after an import, or null. Only another folder,
    /// chosen with the tick, sets it: the default folder already is the default, and files used in place stay put.</summary>
    public static string? DefaultToSet(string? copyInto, bool ticked) => ticked ? copyInto : null;

    public static readonly string ExportPasswordText = Bullets(
        "Two certificates on this PC open the VM's virtual TPM. Without them the VM does not start on another PC.",
        "They are saved beside the exported VM, protected by this password.",
        "They open the virtual TPM of every VM made on this PC. Keep the export as safe as the VM's own disk.",
        "The password is needed for the import and cannot be recovered.",
        "It is reused for this VM until Settings closes, and is never saved.");

    public static readonly string ImportPasswordText = Bullets(
        "The certificates for the VM's virtual TPM are added to this PC first.",
        "Certificates already on this PC are not changed.");

    public static string CopyText(string vmName) => Bullets(
        $"{vmName} is already on this PC and is not changed.",
        "The copy is a separate VM with its own ID and new MAC addresses.");

    public enum EmptyList { None, HyperVOff, ServiceStopped, ServiceStarting, ServiceStopping, NotAnswering, NoVms }

    /// <summary>Why the list is empty; a service that is not running is the cause, so it comes before the rest.</summary>
    public static EmptyList EmptyListState(bool enabled, bool readable, int vms, HyperVServiceState vmms) =>
        vms > 0 ? EmptyList.None
        : !enabled ? EmptyList.HyperVOff
        : vmms == HyperVServiceState.Stopped ? EmptyList.ServiceStopped
        : vmms == HyperVServiceState.Starting ? EmptyList.ServiceStarting
        : vmms == HyperVServiceState.Stopping ? EmptyList.ServiceStopping
        : !readable ? EmptyList.NotAnswering
        : EmptyList.NoVms;

    /// <summary>The words for <paramref name="state"/>, or null for <see cref="EmptyList.None"/>.</summary>
    public static string? EmptyListText(EmptyList state) => state switch
    {
        EmptyList.HyperVOff => "Hyper-V is not enabled on this PC, so there are no VMs to export. Import offers to enable it.",
        EmptyList.ServiceStopped => "VM management is stopped.",
        EmptyList.ServiceStarting => "VM management is starting…",
        EmptyList.ServiceStopping => "VM management is stopping.",
        EmptyList.NotAnswering => NotAnswering,
        EmptyList.NoVms => "There are no VMs on this PC.",
        _ => null,
    };

    public const string NotAnswering =
        "Hyper-V does not answer. If it was just enabled, restart Windows. Otherwise check that the service "
      + "Hyper-V Virtual Machine Management is running.";

    public const string EnableHyperVPrompt =
        "Hyper-V is not enabled on this PC, so no VM can be imported.\n\n"
      + "Enable it now? Windows has to be restarted afterwards.";

    public const string RestartNeeded =
        "Hyper-V is enabled. Restart Windows to finish, then choose Import again.";

    public static string ManagePrompt(string vmName) =>
        $"{vmName} is imported.\n\nAdd it to the managed VMs? The app reconnects the network adapter of a managed VM "
      + "when the host network changes.";

    /// <summary>What to say instead of Hyper-V's own text when a network folder denied an export; null for any
    /// other failure. Hyper-V writes the files itself, with the PC's account rather than the user's.</summary>
    public static string? ShareAccessRefusal(string folder, string hyperVError, string pcName) =>
        ExportDestination.IsShare(folder) && hyperVError.Contains("0x80070005", StringComparison.OrdinalIgnoreCase)
            ? "Hyper-V writes with this PC's computer account, which the share denies.\n"
            + $"Grant {pcName}$ share permission Change and NTFS permission Modify on the destination folder.\n"
            + "Computer accounts need a domain; a workgroup PC must export to a local disk."
            : null;
}
