using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <summary>What to import and where to keep it.</summary>
/// <param name="CopyInto">The folder the VM gets its own folder in; null uses the export where it is.</param>
/// <param name="CopyName">Set to import as a copy, with a new VM ID and new MAC addresses.</param>
/// <param name="MakeDefault">Also keep new VMs in <paramref name="CopyInto"/>, once the import succeeded.</param>
public sealed record VmImportRequest(string Folder, string? CopyInto, string? CopyName, bool MakeDefault = false);

/// <summary>Imports a VM from a folder <see cref="VmExporter"/> made.</summary>
public sealed class VmImporter(IVmTransferHost host, GuardianCertificates certificates, ILogger log)
{
    public bool IsOnThisPc(VmExportManifest manifest) => host.VmExists(manifest.VmId);

    public string DefaultFolder() => host.DefaultVmFolder();

    /// <exception cref="VmTransferException">Refused or failed.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before the VM was registered.</exception>
    public ImportedVm Import(VmImportRequest request, string? password, IProgress<ExportProgress> progress, CancellationToken ct)
    {
        var manifest = VmExportManifest.ReadFrom(request.Folder);
        if (request.CopyName is null && host.VmExists(manifest.VmId))
            throw new VmTransferException($"{manifest.VmName} is already on this PC. It can only be imported as a copy.");

        var notes = new List<string>();
        if (GuardianCertificates.FilesIn(request.Folder).Count > 0)
        {
            progress.Report(ImportProgressRules.WithStep(null, ImportProgressRules.CertificatesStep));
            var result = certificates.Import(request.Folder, password ?? "");
            foreach (var subject in result.SameNameOnHost)
                notes.Add($"This PC already had a different certificate named \"{subject}\". Both are kept.");
        }
        else if (manifest.HasVirtualTpm)
            throw new VmTransferException($"{manifest.VmName} has a virtual TPM, but the certificate files that open it are missing from the folder. Nothing was imported.");

        var name = request.CopyName ?? manifest.VmName;
        log.LogInformation("Import: '{Vm}' started ({Kind})", name, request.CopyName is null ? "same ID" : "copy");

        ImportedVm vm;
        if (request.CopyInto is null)
        {
            vm = host.Register(request.Folder, request.CopyName, step => progress.Report(ImportProgressRules.WithStep(null, step)), ct);
        }
        else
        {
            var folder = VmTransferRules.UnusedFolder(request.CopyInto, name);
            Directory.CreateDirectory(folder);
            try
            {
                var root = ExportedFiles.Locate(request.Folder);
                // The certificates open every VM of the old PC, so they are not spread to the VM's folder.
                var plan  = FolderCopy.Plan(root, folder, [Path.Combine(root, VmExportManifest.FileName), .. GuardianCertificates.FilesIn(root)]);
                var files = plan.Select(p => ImportProgressRules.Describe(p.From, new FileInfo(p.From).Length)).ToList();
                var last  = ImportProgressRules.FromCopied(files, new long[files.Count]);
                FolderCopy.CopyFiles(plan, copied => progress.Report(last = ImportProgressRules.FromCopied(files, copied)), ct);
                vm = host.Register(folder, request.CopyName, step => progress.Report(ImportProgressRules.WithStep(last, step)), ct);
            }
            catch
            {
                PartialFolder.Delete(folder, log);
                throw;
            }
        }
        log.LogInformation("Import: '{Vm}' ({Id}) registered", vm.Name, vm.Id);
        if (VmTransferRules.DefaultToSet(request.CopyInto, request.MakeDefault) is { } newDefault)
        {
            try
            {
                host.SetDefaultVmFolder(newDefault);
                notes.Add($"New VMs are kept in {newDefault}.");
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Import: the default folder for new VMs was not changed");
                notes.Add($"The default folder for new VMs was not changed: {ex.Message}");
            }
        }
        return vm with { Notes = [.. notes, .. vm.Notes] };
    }
}

/// <summary>Where Hyper-V put the VM inside an export folder.</summary>
public static class ExportedFiles
{
    public const string Definitions = "Virtual Machines";
    public const string Disks       = "Virtual Hard Disks";
    public const string Checkpoints = "Snapshots";

    /// <summary>The folder with the manifest: the one chosen, or the only one directly inside it.</summary>
    /// <exception cref="VmTransferException">There is none, or more than one.</exception>
    public static string FindExport(string chosen)
    {
        static bool IsExport(string folder) => File.Exists(Path.Combine(folder, VmExportManifest.FileName));

        if (IsExport(chosen)) return chosen;
        return Directory.GetDirectories(chosen).Where(IsExport).Take(2).ToList() switch
        {
            [var only] => only,
            [] => throw new VmTransferException($"No export was found there. Choose the folder that holds {VmExportManifest.FileName}."),
            _ => throw new VmTransferException("There are several exports there. Choose the folder named after one VM."),
        };
    }

    /// <summary>The folder that holds "Virtual Machines": the one given, or one directly inside it.</summary>
    /// <exception cref="VmTransferException">There is none.</exception>
    public static string Locate(string folder)
    {
        foreach (var candidate in Directory.GetDirectories(folder).Prepend(folder))
            if (Directory.Exists(Path.Combine(candidate, Definitions))) return candidate;
        throw new VmTransferException($"The folder holds no \"{Definitions}\" folder, so there is no VM to import.");
    }

    /// <summary>The VM's definition file, directly in "Virtual Machines".</summary>
    /// <exception cref="VmTransferException">There is not exactly one.</exception>
    public static string DefinitionIn(string root)
    {
        var files = Directory.GetFiles(Path.Combine(root, Definitions), "*.vmcx");
        return files.Length == 1 ? files[0]
            : throw new VmTransferException("The folder does not hold exactly one VM definition, so it cannot be told which VM to import.");
    }
}
