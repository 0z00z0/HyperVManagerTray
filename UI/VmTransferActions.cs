using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;

namespace HyperVManagerTray.UI;

/// <summary>Runs one VM export, import or change of its files at a time, off the UI thread, and holds its progress. Owned by
/// <see cref="TrayMenu"/>, so closing Settings neither stops the work nor loses sight of it.</summary>
internal sealed class VmTransferActions(DispatcherQueue ui, Action<string, string, bool> notify)
{
    private static string Title => $"{AppInfo.Name} — virtual machines";

    private CancellationTokenSource? _cancel;
    private readonly Stopwatch _clock = new();

    /// <summary>What is running, or how the last one ended. Read and written on the UI thread.</summary>
    public string Status  { get; private set; } = "";
    public bool   IsError { get; private set; }
    public int    Percent { get; private set; }

    /// <summary>The figures of the export or import that is running, else null.</summary>
    public ExportProgress? Figures { get; private set; }
    public TimeSpan Elapsed => _clock.Elapsed;
    public bool   Busy    => _cancel is not null;
    public bool   CanCancel { get; private set; }

    /// <summary>Raised on the UI thread whenever any of the above moved.</summary>
    public event Action? Changed;

    public VmExporter Exporter { get; } = new(new HyperVTransferHost(UiActivityLog.Logger),
        new GuardianCertificates(UiActivityLog.Logger), UiActivityLog.Logger);

    public ProxmoxExporter Proxmox { get; } = new(new HyperVTransferHost(UiActivityLog.Logger), UiActivityLog.Logger);

    public VmImporter Importer { get; } = new(new HyperVTransferHost(UiActivityLog.Logger),
        new GuardianCertificates(UiActivityLog.Logger), UiActivityLog.Logger);

    public VmSummaryReader Summaries { get; } = new(UiActivityLog.Logger);

    public VmFilesHost Files { get; } = new(UiActivityLog.Logger);

    public VmDiskCompactor Compactor { get; } = new(UiActivityLog.Logger);

    public VmRenamer Renamer { get; } = new(UiActivityLog.Logger);

    public VmCloner Cloner { get; } = new(new HyperVTransferHost(UiActivityLog.Logger),
        new VmSummaryReader(UiActivityLog.Logger), UiActivityLog.Logger);

    /// <summary>Runs <paramref name="work"/> and reports how it ended. Call on the UI thread. Never throws.</summary>
    /// <param name="cancelled">The sentence for a cancel; null when the work cannot be cancelled.</param>
    /// <returns>The result, or null when it failed, was cancelled, or something else is running.</returns>
    public async Task<T?> RunAsync<T>(string running, Func<UiProgress, CancellationToken, T> work,
        Func<T, string> outcome, string? cancelled) where T : class
    {
        if (Busy) return null;
        using var cancel = _cancel = new CancellationTokenSource();
        CanCancel = cancelled is not null;
        Percent   = 0;
        _clock.Restart();
        Set(running, isError: false);

        var progress = new UiProgress(ui, (percent, figures) =>
        {
            if (_cancel != cancel) return;
            (Percent, Figures) = (percent, figures);
            Changed?.Invoke();
        });
        // Keeps the elapsed time moving while a copy reports nothing.
        var tick = ui.CreateTimer();
        tick.Interval = TimeSpan.FromSeconds(1);
        tick.Tick += (_, _) => { if (Figures is not null) Changed?.Invoke(); };
        tick.Start();
        T? result = null;
        string message;
        bool failed = false;
        try
        {
            result  = await Task.Run(() => work(progress, cancel.Token)).ConfigureAwait(true);
            message = outcome(result);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { message = cancelled ?? "Cancelled."; }
        catch (VmTransferException ex) { message = ex.Message; failed = true; }
        catch (Exception ex)
        {
            UiActivityLog.Logger.LogWarning(ex, "{Work} failed", running);
            message = $"It did not work: {ex.Message} Details are in the UI log.";
            failed  = true;
        }
        if (failed) UiActivityLog.Logger.LogWarning("{Work} Ended with: {Message}", running, message);

        tick.Stop();
        _cancel   = null;
        Figures   = null;
        CanCancel = false;
        Set(message, failed);
        notify(Title, message, failed);
        return result;
    }

    public void Cancel()
    {
        if (!CanCancel) return;
        CanCancel = false;
        _cancel?.Cancel();
        Set("Cancelling. Hyper-V may need a moment to stop.", isError: false);
    }

    private void Set(string status, bool isError)
    {
        Status  = status;
        IsError = isError;
        Changed?.Invoke();
    }

    /// <summary>Takes a plain percentage, or the figures of an export or import, from any thread.</summary>
    internal sealed class UiProgress(DispatcherQueue ui, Action<int, ExportProgress?> show) : IProgress<int>, IProgress<ExportProgress>
    {
        public void Report(int value) => ui.TryEnqueue(() => show(value, null));
        public void Report(ExportProgress value) => ui.TryEnqueue(() => show(value.Percent, value));
    }
}
