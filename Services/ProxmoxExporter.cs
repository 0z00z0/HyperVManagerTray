using System.Text;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Copies a VM's disks into a new folder, with a script and instructions for Proxmox VE.</summary>
public sealed class ProxmoxExporter(IVmTransferHost host, ILogger log)
{
    /// <summary>Reads the VM and refuses it now rather than after the questions have been answered.</summary>
    /// <exception cref="VmTransferException">The VM cannot be exported as it is.</exception>
    public VmHardware Check(string vmId)
    {
        var vm = host.ReadHardware(vmId);
        return ProxmoxFiles.Refusal(vm) is { } refusal ? throw new VmTransferException(refusal) : vm;
    }

    /// <summary>Exports into a folder in <paramref name="parent"/>. A failure or cancel leaves nothing.</summary>
    /// <returns>The folder.</returns>
    public string Export(string vmId, string parent, ProxmoxOptions options, IProgress<ExportProgress> progress, CancellationToken ct)
    {
        var vm     = Check(vmId);
        var folder = Path.Combine(parent, VmTransferRules.FolderName(vm.Name) + " for Proxmox");
        if (File.Exists(folder) || Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new VmTransferException($"{folder} already exists and is not empty. Choose another destination, or move that folder first. Nothing is overwritten.");

        log.LogInformation("Proxmox export: '{Vm}' ({Id}) started", vm.Name, vm.Id);
        Directory.CreateDirectory(folder);
        try
        {
            var disks = vm.Disks.Select(disk => new VmFile(VmFileKind.Disk, disk, disk, new FileInfo(disk).Length)).ToList();
            FolderCopy.CopyFiles([.. vm.Disks.Select((disk, i) => (disk, Path.Combine(folder, ProxmoxFiles.DiskName(vm, i))))],
                copied => progress.Report(ExportProgressRules.FromSizes(disks, [.. copied.Select(bytes => (long?)bytes)])), ct);
            Check(vmId);   // started during the copy means the disks do not belong together

            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(Path.Combine(folder, ProxmoxFiles.InstructionsName), ProxmoxFiles.Instructions(vm, options), utf8);
            File.WriteAllText(Path.Combine(folder, ProxmoxFiles.ScriptName), ProxmoxFiles.Script(vm, options), utf8);
        }
        catch
        {
            PartialFolder.Delete(folder, log);
            throw;
        }
        log.LogInformation("Proxmox export: '{Vm}' ({Id}) complete", vm.Name, vm.Id);
        return folder;
    }
}
