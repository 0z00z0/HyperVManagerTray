using System.Text.Json;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>Written last into an export folder, so its presence means the export is complete.</summary>
public sealed record VmExportManifest(string VmId, string VmName, bool HasVirtualTpm, DateTimeOffset ExportedAt)
{
    public const string FileName = "vm-export.json";

    public void WriteTo(string folder) =>
        File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(this));

    /// <exception cref="VmTransferException">The folder does not hold a complete export.</exception>
    public static VmExportManifest ReadFrom(string folder)
    {
        try
        {
            if (JsonSerializer.Deserialize<VmExportManifest>(File.ReadAllText(Path.Combine(folder, FileName)))
                is { VmId.Length: > 0, VmName.Length: > 0 } manifest)
                return manifest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* reported below */ }
        throw new VmTransferException(
            "That folder is not a complete export made by this app. Choose the folder named after the VM, "
          + $"the one that holds {FileName}.");
    }
}

/// <param name="Warning">What Hyper-V added when it finished with a warning, else null.</param>
public sealed record VmExport(string Folder, string? Warning);

/// <summary>Exports a VM, with the certificates its virtual TPM needs, into a new folder.</summary>
public sealed class VmExporter(IVmTransferHost host, GuardianCertificates certificates, ILogger log)
{
    /// <summary>Reads the VM and refuses it now rather than after the questions have been answered.</summary>
    /// <exception cref="VmTransferException">The VM cannot be exported as it is.</exception>
    public VmTransferFacts Check(string vmId)
    {
        var vm = host.Read(vmId);
        return VmTransferRules.ExportRefusal(vm.Name, vm.State) is { } refusal ? throw new VmTransferException(refusal) : vm;
    }

    /// <summary>Exports into a new folder in <paramref name="parent"/>. A failure or cancel leaves nothing.</summary>
    /// <param name="password">Protects the certificate files; needed only for a VM with a virtual TPM.</param>
    public VmExport Export(string vmId, string parent, string? password, IProgress<ExportProgress> progress, CancellationToken ct)
    {
        var vm = Check(vmId);
        if (vm.HasVirtualTpm && string.IsNullOrEmpty(password))
            throw new VmTransferException($"A password is needed for the virtual TPM certificates of {vm.Name}.");

        var folder = Path.Combine(parent, VmTransferRules.FolderName(vm.Name));
        if (Path.Exists(folder))
            throw new VmTransferException($"{folder} already exists. Choose another destination, or move that folder first. Nothing is overwritten.");

        // Read first, so a missing certificate stops the export before hours of copying.
        var certificateFiles = vm.HasVirtualTpm ? certificates.Read(password!) : [];

        log.LogInformation("Export: '{Vm}' ({Id}) started", vm.Name, vm.Id);
        Directory.CreateDirectory(folder);
        string? warning;
        try
        {
            using var perDisk = new ExportFolderProgress(FilesOf(vm), folder, progress);
            try { warning = host.ExportVm(vm.Id, folder, perDisk, ct); }
            catch (VmTransferException ex)
                when (VmTransferRules.ShareAccessRefusal(folder, ex.Message, Environment.MachineName) is { } refusal)
            {
                log.LogWarning("Export: '{Vm}' was denied by the share: {Error}", vm.Name, ex.Message);
                throw new VmTransferException(refusal, ex);
            }
            ct.ThrowIfCancellationRequested();
            certificates.Write(folder, certificateFiles);   // only now: Hyper-V gets an empty folder
            new VmExportManifest(vm.Id, vm.Name, vm.HasVirtualTpm, DateTimeOffset.Now).WriteTo(folder);
        }
        catch
        {
            PartialFolder.Delete(folder, log);
            throw;
        }
        log.LogInformation("Export: '{Vm}' ({Id}) complete", vm.Name, vm.Id);
        return new VmExport(folder, warning);
    }

    /// <summary>The files to show progress for. An export is not stopped because they cannot be read.</summary>
    private IReadOnlyList<VmFile> FilesOf(VmTransferFacts vm)
    {
        try { return host.ReadFiles(vm.Id); }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Export: the files of '{Vm}' could not be read, so only the total is shown", vm.Name);
            return [];
        }
    }
}

/// <summary>Removes a folder a failed or cancelled operation had created itself.</summary>
internal static class PartialFolder
{
    public static void Delete(string folder, ILogger log)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) { log.LogWarning(ex, "The unfinished folder could not be removed"); }
    }
}
