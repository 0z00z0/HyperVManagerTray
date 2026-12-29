namespace HyperVManagerTray.Services;

/// <summary>What an export needs to know about a VM. <paramref name="State"/> is named as
/// <see cref="Helpers.WmiVmMapper.MapState"/> names it.</summary>
public sealed record VmTransferFacts(string Id, string Name, string State, bool HasVirtualTpm);

/// <summary>A registered VM, and what had to be left out of it because this PC lacks it.</summary>
public sealed record ImportedVm(string Id, string Name, IReadOnlyList<string> Notes);

/// <summary>The Hyper-V side of an export and import, apart so the rest is testable without a host.</summary>
public interface IVmTransferHost
{
    /// <summary>Reads the VM as it is now.</summary>
    /// <exception cref="Helpers.VmTransferException">The VM is not on this host.</exception>
    VmTransferFacts Read(string vmId);

    /// <summary>Reads the VM's hardware as it is now.</summary>
    /// <exception cref="Helpers.VmTransferException">The VM is not on this host, or a disk cannot be moved.</exception>
    Helpers.VmHardware ReadHardware(string vmId);

    /// <summary>The files the VM consists of, with their sizes.</summary>
    IReadOnlyList<Helpers.VmFile> ReadFiles(string vmId);

    /// <summary>Exports the VM straight into <paramref name="folder"/>, which exists. Returns only when Hyper-V
    /// has stopped writing, a cancelled export included.</summary>
    /// <returns>Hyper-V's warning when it finished with one, else null.</returns>
    string? ExportVm(string vmId, string folder, IProgress<int> progress, CancellationToken ct);

    bool VmExists(string vmId);

    /// <summary>The folder Hyper-V keeps new VMs in.</summary>
    string DefaultVmFolder();

    /// <summary>Makes <paramref name="folder"/> the folder Hyper-V keeps new VMs in. The default for virtual
    /// hard disks is not changed.</summary>
    void SetDefaultVmFolder(string folder);

    /// <summary>Registers the VM whose files lie in <paramref name="folder"/>, using them where they are.</summary>
    /// <param name="newName">Set for a copy, which also gets a new VM ID and new MAC addresses.</param>
    /// <param name="step">Told what is under way, in the words of <see cref="Helpers.ImportProgressRules"/>.</param>
    ImportedVm Register(string folder, string? newName, Action<string> step, CancellationToken ct);
}
