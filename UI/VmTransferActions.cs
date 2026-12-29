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

    /// <summary>What is running, or how the last one ended. Read and written on the UI thread.</summary>
    public string Status  { get; private set; } = "";
    public bool   IsError { get; private set; }
    public int    Percent { get; private set; }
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

    /// <summary>Runs <paramref name="work"/> and reports how it ended. Call on the UI thread. Never throws.</summary>
    /// <param name="cancelled">The sentence for a cancel; null when the work cannot be cancelled.</param>
    /// <returns>The result, or null when it failed, was cancelled, or something else is running.</returns>
    public async Task<T?> RunAsync<T>(string running, Func<IProgress<int>, CancellationToken, T> work,
        Func<T, string> outcome, string? cancelled) where T : class
    {
        if (Busy) return null;
        using var cancel = _cancel = new CancellationTokenSource();
        CanCancel = cancelled is not null;
        Percent   = 0;
        Set(running, isError: false);

        var progress = new UiProgress(ui, percent => { Percent = percent; if (Busy) Changed?.Invoke(); });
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

        _cancel   = null;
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

    private sealed class UiProgress(DispatcherQueue ui, Action<int> show) : IProgress<int>
    {
        public void Report(int value) => ui.TryEnqueue(() => show(value));
    }
}
