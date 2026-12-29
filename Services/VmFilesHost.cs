using System.Management;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using static HyperVManagerTray.Services.HyperVWmi;

namespace HyperVManagerTray.Services;

/// <summary>Reads where a VM's files are, and moves them with a Hyper-V storage migration on the same PC.
/// BLOCKING.</summary>
public sealed class VmFilesHost(ILogger log)
{
    private const string MigrationService = "Msvm_VirtualSystemMigrationService";
    private const ushort StorageOnly      = 32769;

    /// <exception cref="VmTransferException">The VM is not on this host.</exception>
    public VmFiles Read(string vmId)
    {
        var scope = Connect();
        using var vm       = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        using var settings = SettingsOf(vm);
        var id    = HostIdentity.Bare(vm["Name"] as string);
        var files = new List<VmFile>();

        var configurationRoot = Text(settings, "ConfigurationDataRoot");
        var configuration     = Path.Combine(configurationRoot, Text(settings, "ConfigurationFile"));
        files.AddRange(FilesNamed(VmFileKind.Configuration, configuration));
        var guestState = Path.Combine(Text(settings, "GuestStateDataRoot"), Text(settings, "GuestStateFile"));
        if (Path.IsPathFullyQualified(guestState) && File.Exists(guestState)
            && !files.Any(f => string.Equals(f.Path, guestState, StringComparison.OrdinalIgnoreCase)))
            files.Add(new VmFile(VmFileKind.Configuration, "", guestState, SizeOf(guestState)));

        bool physical   = UsesPhysicalDisk(settings);
        var current     = DiskFilesOf(settings);
        var named       = new List<string>(current);
        var checkpointRoot = Text(settings, "SnapshotDataRoot");
        foreach (var checkpoint in CheckpointsOf(vm))
            using (checkpoint)
            {
                physical |= UsesPhysicalDisk(checkpoint);
                named.AddRange(DiskFilesOf(checkpoint));
                var checkpointId = Text(checkpoint, "InstanceID").Split(':')[^1];
                files.AddRange(FilesNamed(VmFileKind.Checkpoint,
                    Path.Combine(checkpointRoot, ExportedFiles.Checkpoints, checkpointId + ".vmcx")));
            }
        files.AddRange(DisksFrom(scope, named));

        string[] roots = [configurationRoot, checkpointRoot, Text(settings, "SwapFileDataRoot")];
        return new VmFiles(id, vm["ElementName"] as string ?? "", StateOf(vm), physical,
            [.. roots.Where(Path.IsPathFullyQualified)], files,
            VmStorageRules.OwnFolder(configurationRoot, DefaultVmFolder(scope), PathsOfOtherVms(scope, id)));
    }

    /// <summary>The folder Hyper-V keeps new VMs in, or null when it does not say.</summary>
    public string? DefaultFolder() => DefaultVmFolder(Connect());

    /// <summary>Why the files cannot be moved to a folder for the VM in <paramref name="root"/>, or null.</summary>
    public string? Refusal(VmFiles vm, string root)
    {
        if (ExportDestination.IsShare(root)) return "Choose a folder on a disk in this PC.";
        if (DestinationVolume.Refusal(root, log) is { } refusal) return refusal;
        var target = VmStorageRules.Destination(root, vm.Name);
        return VmStorageRules.MoveRefusal(vm, target, EmptyFolders.HasFiles(target), DestinationVolume.FreeBytes(root));
    }

    /// <summary>Asks the VM's operating system to shut down, and waits until the VM is off.</summary>
    /// <returns>The VM's name.</returns>
    /// <exception cref="VmTransferException">The guest cannot be asked, or refused.</exception>
    public string ShutDown(string vmId, CancellationToken ct)
    {
        var scope = Connect();
        using (var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host."))
            if (StateOf(vm) == "Running")
            {
                var answer = RequestGuestShutdown(scope, (string)vm["Name"]);
                if (answer is null) throw new VmTransferException(VmFailureText.NoShutdownSupport().Full);
                if (answer is not (0 or 4096)) throw new VmTransferException(VmFailureText.ForShutdownRefusal(answer.Value).Full);
            }
        while (true)
        {
            using (var vm = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host."))
                if (StateOf(vm) is "Off" or "Saved") return vm["ElementName"] as string ?? "";
            if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2))) ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Moves every file of the VM to a folder for it in <paramref name="root"/>, then reads the paths again.</summary>
    /// <param name="makeDefault">Also keep new VMs in <paramref name="root"/>, once the move succeeded.</param>
    /// <returns>How it ended, a cancel included.</returns>
    /// <exception cref="VmTransferException">It was refused, or did not finish.</exception>
    public string Move(string vmId, string root, bool makeDefault, IProgress<int> progress, CancellationToken ct)
    {
        var before = Read(vmId);
        if ((VmStorageRules.StoppedRefusal(before.Name, before.State) ?? Refusal(before, root)) is { } refusal)
            throw new VmTransferException(refusal);
        ct.ThrowIfCancellationRequested();

        var target = VmStorageRules.Destination(root, before.Name);
        log.LogInformation("Move: '{Vm}' ({Id}) to {Target} started", before.Name, before.Id, target);

        string? warning = null, failure = null;
        try { warning = Migrate(vmId, target, progress, ct); }
        catch (OperationCanceledException) { failure = $"The move of {before.Name} was cancelled."; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Move: '{Vm}' failed", before.Name);
            failure = $"{before.Name} was not moved. {ex.Message}";
        }

        VmFiles after;
        try { after = Read(vmId); }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Move: the paths of '{Vm}' could not be read afterwards", before.Name);
            throw new VmTransferException((failure ?? $"The move of {before.Name} finished.") + " Where its files are now could not be read.", ex);
        }
        if (failure is not null)
        {
            failure += " " + VmStorageRules.Whereabouts(after);
            return ct.IsCancellationRequested ? failure : throw new VmTransferException(failure);
        }
        if (VmStorageRules.LeftBehind(after, target) is { Count: > 0 } left)
            throw new VmTransferException($"{before.Name} is moved, but Hyper-V still reports these elsewhere: {string.Join("; ", left)}.");

        if (before.OwnFolder is { } old) EmptyFolders.DeleteIn(old);
        log.LogInformation("Move: '{Vm}' ({Id}) complete", before.Name, before.Id);

        var outcome = $"{before.Name} is moved to {target}." + (warning is null ? "" : $" Hyper-V added a warning: {warning}");
        if (!makeDefault) return outcome;
        try { SetDefaultFolder(root); }
        catch (Exception ex)
        {
            throw new VmTransferException($"{outcome} The default location for new VMs was not changed: {ex.Message}", ex);
        }
        return $"{outcome} New VMs are kept in {root}.";
    }

    private static string? Migrate(string vmId, string target, IProgress<int> progress, CancellationToken ct)
    {
        var scope = Connect();
        using var vm       = FindVm(scope, vmId) ?? throw new VmTransferException("The VM is no longer on this host.");
        using var settings = SettingsOf(vm);
        settings["ConfigurationDataRoot"] = target;
        settings["SnapshotDataRoot"]      = target;
        settings["SwapFileDataRoot"]      = target;

        // Only the current disks: Hyper-V takes the checkpoint files each depends on along with it.
        var folder = Path.Combine(target, ExportedFiles.Disks);
        var disks  = new List<string>();
        foreach (var storage in Related(settings, "Msvm_StorageAllocationSettingData", Component))
            using (storage)
            {
                if (!IsHardDisk(storage) || storage["HostResource"] is not string[] { Length: > 0 } file || string.IsNullOrEmpty(file[0])) continue;
                storage["HostResource"] = new[] { Path.Combine(folder, Path.GetFileName(file[0])) };
                storage["PoolId"]       = "";
                disks.Add(storage.GetText(TextFormat.CimDtd20));
            }

        using var kind    = new ManagementClass(scope, new ManagementPath("Msvm_VirtualSystemMigrationSettingData"), null);
        using var options = kind.CreateInstance();
        options["MigrationType"] = StorageOnly;

        Directory.CreateDirectory(disks.Count > 0 ? folder : target);
        using var result = Invoke(scope, "MigrateVirtualSystemToHost", p =>
        {
            p["ComputerSystem"]         = vm.Path.Path;
            p["DestinationHost"]        = null;   // this PC
            p["MigrationSettingData"]   = options.GetText(TextFormat.CimDtd20);
            p["NewSystemSettingData"]   = settings.GetText(TextFormat.CimDtd20);
            p["NewResourceSettingData"] = disks.Count > 0 ? disks.ToArray() : null;
        }, MigrationService);
        return Finish(scope, result, progress, ct);
    }

    private static void SetDefaultFolder(string root)
    {
        var scope = Connect();
        using var settings = Query(scope, "SELECT * FROM Msvm_VirtualSystemManagementServiceSettingData").First();
        settings["DefaultExternalDataRoot"] = root;
        Run(scope, "ModifyServiceSettings", p => p["SettingData"] = settings.GetText(TextFormat.WmiDtd20));
    }

    private static List<string> PathsOfOtherVms(ManagementScope scope, string vmId)
    {
        var paths = new List<string>();
        foreach (var vm in Query(scope, "SELECT * FROM Msvm_ComputerSystem WHERE Caption='Virtual Machine'"))
            using (vm)
            {
                if (HostIdentity.Same(vm["Name"] as string, vmId)) continue;
                using var settings = SettingsOf(vm);
                paths.Add(Text(settings, "ConfigurationDataRoot"));
                paths.AddRange(DiskFilesOf(settings));
            }
        return paths;
    }

    /// <summary>The disks in <paramref name="named"/> and every disk they depend on, each once.</summary>
    private List<VmFile> DisksFrom(ManagementScope scope, List<string> named)
    {
        var mine  = named.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, VmFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var disk in named)
        {
            var chain = new List<string>();
            for (string? next = disk; next is not null && !chain.Contains(next, StringComparer.OrdinalIgnoreCase); next = ParentOf(scope, next))
                chain.Add(next);
            // The checkpoint files of a disk are shown under the name of the disk they started from.
            bool IsMine(string path) => mine.Contains(path) || path.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase);
            var group = chain.Last(IsMine);
            foreach (var path in chain)
                files.TryAdd(path, new VmFile(IsMine(path) ? VmFileKind.Disk : VmFileKind.ParentDisk, group, path, SizeOf(path)));
        }
        return [.. files.Values];
    }

    private string? ParentOf(ManagementScope scope, string path)
    {
        try { return ReadDisk(scope, path).Parent; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Files: a disk could not be read");
            return null;
        }
    }

    private static bool UsesPhysicalDisk(ManagementObject settings)
    {
        bool found = false;
        foreach (var drive in Related(settings, "Msvm_ResourceAllocationSettingData", Component))
            using (drive) found |= IsPhysicalDisk(drive);
        return found;
    }

    /// <summary>The file and those beside it that carry the same ID: the state and the guest's firmware.</summary>
    private static IEnumerable<VmFile> FilesNamed(VmFileKind kind, string file)
    {
        if (!Path.IsPathFullyQualified(file)) return [];
        var folder = Path.GetDirectoryName(file)!;
        string[] found = Directory.Exists(folder) ? Directory.GetFiles(folder, Path.GetFileNameWithoutExtension(file) + ".*") : [];
        return found.Append(file).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(f => string.Equals(f, file, StringComparison.OrdinalIgnoreCase))
            .Select(f => new VmFile(kind, "", f, SizeOf(f)));
    }

    private static long? SizeOf(string path)
    {
        try { return new FileInfo(path) is { Exists: true } file ? file.Length : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Text(ManagementObject from, string property) => from[property] as string ?? "";
}
