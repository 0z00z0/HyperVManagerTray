using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.Services;

/// <param name="Names">The names of the VMs on this PC.</param>
/// <param name="Folder">Hyper-V's default folder, or null when the clone cannot be kept there.</param>
public sealed record VmCloneOffer(CloneSource Source, IReadOnlyList<string> Names, string? Folder);

/// <summary>Creates a VM with the hardware of another and empty disks. The source is only read. BLOCKING.</summary>
public sealed class VmCloner(HyperVTransferHost host, VmSummaryReader summaries, ILogger log)
{
    // Inside the new VM's folder, so everything a clone creates is in one place.
    private const string TemporaryFolder = "Temporary";

    /// <summary>Reads the VM and refuses it now rather than after the questions have been answered.</summary>
    /// <exception cref="VmTransferException">The VM cannot be cloned as it is.</exception>
    public VmCloneOffer Check(string vmId)
    {
        var source = host.ReadForClone(vmId, summaries);
        if (VmCloneRules.SourceRefusal(source) is { } refusal) throw new VmTransferException(refusal);
        var folder = host.DefaultFolder();
        return new VmCloneOffer(source, host.VmNames(), folder is not null && FolderRefusal(source, folder) is null ? folder : null);
    }

    /// <summary>Why the clone cannot be kept in <paramref name="root"/>, or null.</summary>
    public string? FolderRefusal(CloneSource source, string root) =>
        VmCloneRules.PathRefusal(root) ?? DestinationVolume.Refusal(root, log)
            ?? VmCloneRules.SpaceRefusal(source, DestinationVolume.FreeBytes(root));

    /// <summary>Creates the VM in a new folder in <paramref name="root"/>. A failure or cancel removes what was created.</summary>
    /// <exception cref="VmTransferException">Refused or failed.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before the VM was made real.</exception>
    public ImportedVm Clone(string vmId, string name, string root, IProgress<ExportProgress> progress, CancellationToken ct)
    {
        void Step(string step) => progress.Report(ImportProgressRules.WithStep(null, step));

        var (source, names, _) = Check(vmId);
        if ((VmCloneRules.NameRefusal(name, names) ?? FolderRefusal(source, root)) is { } refusal) throw new VmTransferException(refusal);

        var folder     = VmTransferRules.UnusedFolder(root, name);
        var definition = Path.Combine(folder, TemporaryFolder);
        var disks      = VmCloneRules.NewDisks(source, Path.Combine(folder, ExportedFiles.Disks), name);

        log.LogInformation("Clone: '{Vm}' ({Id}) as '{Name}' started", source.Name, source.Id, name);
        ImportedVm vm;
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var part in new[] { ExportedFiles.Disks, ExportedFiles.Checkpoints, TemporaryFolder })
                Directory.CreateDirectory(Path.Combine(folder, part));

            Step(VmCloneRules.CopyStep);
            host.ExportDefinition(source.Id, definition, ct);
            Step(VmCloneRules.DisksStep);
            foreach (var disk in disks)
            {
                ct.ThrowIfCancellationRequested();
                host.CreateDisk(disk, ct);
            }
            vm = host.RegisterClone(source, definition, folder, name, disks, Step, ct);
        }
        catch (VmTransferException ex) when (ex.FilesInUse)
        {
            // Without its files, Hyper-V would keep an entry that cannot be opened.
            throw new VmTransferException($"{ex.Message} Its files are kept in {folder}.", ex);
        }
        catch
        {
            PartialFolder.Delete(folder, log);
            throw;
        }
        PartialFolder.Delete(definition, log);
        log.LogInformation("Clone: '{Vm}' ({Id}) created", vm.Name, vm.Id);
        return vm;
    }
}
