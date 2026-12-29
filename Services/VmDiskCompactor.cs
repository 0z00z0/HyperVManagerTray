using System.Diagnostics;
using System.Management;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using HyperVManagerTray.Helpers;
using static HyperVManagerTray.Services.HyperVWmi;

namespace HyperVManagerTray.Services;

/// <summary>Compacts one virtual disk file at a time through <c>Msvm_ImageManagementService</c>. BLOCKING.</summary>
public sealed class VmDiskCompactor(ILogger log)
{
    /// <summary>The VM's disk files, checkpoint files included, each with why it cannot be compacted.</summary>
    /// <exception cref="VmTransferException">The VM is not on this host.</exception>
    public (string VmName, IReadOnlyList<CompactableDisk> Disks) Read(string vmId)
    {
        var scope    = Connect();
        var details  = new Dictionary<string, DiskDetails?>(StringComparer.OrdinalIgnoreCase);
        var parents  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inUse    = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mine     = new List<string>();
        string? name = null, state = null;

        foreach (var vm in AllVms(scope))
            using (vm)
            {
                bool isThis = HostIdentity.Same(vm["Name"] as string, vmId);
                var  shown  = vm["ElementName"] as string ?? "";
                var  now    = StateOf(vm);
                if (isThis) (name, state) = (shown, now);

                using var settings = SettingsOf(vm);
                var files = DiskFilesOf(settings);
                foreach (var checkpoint in CheckpointsOf(vm))
                    using (checkpoint) files.AddRange(DiskFilesOf(checkpoint));

                foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase))
                    foreach (var (path, read) in DiskChain(scope, file))
                    {
                        details[path] = read;
                        if (read?.Parent is { } parent) parents.Add(parent);
                        if (now is not ("Off" or "Saved") && !isThis) inUse.TryAdd(path, shown);
                        // A parent the VM does not name itself may belong to other VMs.
                        if (isThis && (files.Contains(path, StringComparer.OrdinalIgnoreCase)
                            || path.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase))) mine.Add(path);
                    }
            }
        if (name is null || state is null) throw new VmTransferException("The VM is no longer on this host.");

        var attached = AttachedImages(scope);
        return (name, [.. mine.Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new CompactableDisk(path, SizeOf(path),
            details[path]?.Capacity, DiskCompactRules.Refusal(name, state, details[path], inUse.GetValueOrDefault(path),
                parents.Contains(path), attached.Contains(path))))]);
    }

    /// <summary>Attaches the disk read-only for a moment to measure what its volumes use.</summary>
    public UsedSpace UsedSpace(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var space = WhileAttached(path, scope =>
        {
            foreach (var image in Images(scope))
                using (image)
                    if (IsImageOf(image, path)) return AttachedDisk.Measure(image, ct);
            return new UsedSpace(UsedSpaceState.NotFound);
        });
        log.LogInformation("Compact: used space of '{Disk}': {State}, {Bytes} bytes, Windows error {Error}",
            Path.GetFileName(path), space.State, space.Bytes, space.Error);
        return space;
    }

    /// <param name="record">Gets the run when it ends, a failed one included. Called on the calling thread.</param>
    /// <returns>What it freed.</returns>
    /// <exception cref="VmTransferException">It was refused, or did not finish.</exception>
    public string Compact(string vmId, string path, CompactMode mode, Action<CompactRun> record, IProgress<int> progress, CancellationToken ct)
    {
        var clock  = Stopwatch.StartNew();
        var before = SizeOf(path);
        void Record(string? failure) => record(new CompactRun(path, mode, clock.Elapsed, before, SizeOf(path), failure));
        string done;
        try { done = Compact(vmId, path, mode, progress, ct); }
        catch (OperationCanceledException) { Record("Cancelled"); throw; }
        catch (Exception ex) { Record($"Failed: {ex.Message}"); throw; }
        Record(null);
        return done;
    }

    private string Compact(string vmId, string path, CompactMode mode, IProgress<int> progress, CancellationToken ct)
    {
        var disk = Read(vmId).Disks.FirstOrDefault(d => string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase))
            ?? throw new VmTransferException("The VM no longer uses this disk.");
        if (disk.Refusal is { } refusal) throw new VmTransferException(refusal);
        ct.ThrowIfCancellationRequested();

        var name = Path.GetFileName(path);
        log.LogInformation("Compact: '{Disk}' ({Mode}) started", name, mode);
        string? Run(ManagementScope scope)
        {
            using var result = Invoke(scope, "CompactVirtualHardDisk", p =>
            {
                p["Path"] = path;
                p["Mode"] = (ushort)mode;
            }, ImageService);
            return Finish(scope, result, progress, ct);
        }
        var warning = DiskCompactRules.NeedsAttach(mode) ? WhileAttached(path, Run) : Run(Connect());

        var after = SizeOf(path);
        log.LogInformation("Compact: '{Disk}' complete, {Before} to {After} bytes", name, disk.FileSize, after);
        var outcome = mode == CompactMode.Retrim ? $"{name} is trimmed."
            : $"{name} is compacted from {VmStorageRules.SizeText(disk.FileSize)} to {VmStorageRules.SizeText(after)}.";
        return outcome + (warning is null ? "" : $" Hyper-V added a warning: {warning}");
    }

    /// <summary>Runs <paramref name="work"/> with the disk attached read-only and without a drive letter.</summary>
    private T WhileAttached<T>(string path, Func<ManagementScope, T> work)
    {
        var scope = Connect();
        // Someone else's attachment is not ended here.
        if (AttachedImages(scope).Contains(path)) throw new VmTransferException(DiskCompactRules.StillAttached);

        T result = default!;
        ExceptionDispatchInfo? failure = null;
        try
        {
            Run(scope, "AttachVirtualHardDisk", p =>
            {
                p["Path"]              = path;
                p["AssignDriveLetter"] = false;
                p["ReadOnly"]          = true;
            }, ImageService);
            result = work(scope);
        }
        catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }

        if (!Detach(scope, path))
            throw new VmTransferException(string.Join(" ", new[] { failure?.SourceException.Message, DiskCompactRules.StillAttached }.OfType<string>()));
        failure?.Throw();
        return result;
    }

    /// <summary>Detaches the disk, trying again while Windows still holds it.</summary>
    private bool Detach(ManagementScope scope, string path)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (attempt > 0) Thread.Sleep(1000);
            try
            {
                bool attached = false;
                foreach (var image in Images(scope))
                    using (image)
                        if (IsImageOf(image, path))
                        {
                            attached = true;
                            using var result = image.InvokeMethod("DetachVirtualHardDisk", null, WmiLimits.Method());
                            if (Convert.ToUInt32(result["ReturnValue"]) == 0) return true;
                        }
                if (!attached) return true;
            }
            catch (Exception ex) { log.LogWarning(ex, "Compact: a disk was not detached"); }
        }
        return false;
    }

    private static IEnumerable<ManagementObject> Images(ManagementScope scope) => Query(scope, "SELECT * FROM Msvm_MountedStorageImage");

    private static bool IsImageOf(ManagementObject image, string path) =>
        string.Equals(image["Name"] as string, path, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> AttachedImages(ManagementScope scope)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in Images(scope))
            using (image) paths.Add(image["Name"] as string ?? "");
        return paths;
    }
}
