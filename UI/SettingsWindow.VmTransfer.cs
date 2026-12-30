using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Models;
using HyperVManagerTray.Services;

namespace HyperVManagerTray.UI;

/// <summary>Settings → Managed VMs → Advanced: export, import and files of every VM on the host.</summary>
internal sealed partial class SettingsWindow
{
    private readonly VmTransferActions _transfers;
    // Filled from a worker thread.
    private readonly System.Collections.Concurrent.ConcurrentQueue<CompactRun> _compactRuns = new();
    private bool _choosing;   // the export or the Files window is open or on its way

    private readonly HyperVServiceControl _services;
    private readonly Func<Task> _refreshVms;
    // Off while a transfer runs, like the buttons of the VM list.
    private readonly List<Button> _managedRenames = [];
    // The card explaining an empty VM list, and what that list was read from; null while the list has VMs.
    private Border?          _emptyCard;
    private HyperVInventory? _emptyListHost;
    private Action?          _refreshEmptyList;
    private bool             _vmmsStarting;
    private bool             _vmListReloading;
    private string?          _vmmsStartError;

    // Redraws the progress and the buttons. Replaced with the section, so it never touches old controls.
    private Action? _refreshTransfer;

    // Where the state and the hardware of each VM shown go, by VM ID, and what was last read. UI thread only.
    private readonly Dictionary<string, (Border State, Border Hardware)> _summaryPlaces = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, VmSummary> _summaries = new Dictionary<string, VmSummary>();
    private bool     _summariesLoading;
    private DateTime _summariesRead;

    // Where both kinds of export go, as typed. Never saved; the window takes it along when it closes.
    private string _exportDestination = "";

    // By VM ID for an export and by folder for an import. Cleared when the window closes, and never saved or logged.
    private readonly Dictionary<string, string> _certificatePasswords = new(StringComparer.OrdinalIgnoreCase);

    private void OnTransferChanged()
    {
        if (!_closed) _refreshTransfer?.Invoke();
    }

    private UIElement BuildVmTransferSection()
    {
        var panel = new StackPanel { Spacing = 10 };

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var normal = status.Foreground;
        var bar    = new ProgressBar { Maximum = 100 };
        var figures = new ExportProgressView();
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => _transfers.Cancel();
        var progress = new StackPanel { Spacing = 8 };
        progress.Children.Add(status);
        progress.Children.Add(bar);
        progress.Children.Add(figures.Root);
        progress.Children.Add(cancel);
        var progressCard = SettingsStyle.Card(progress);
        panel.Children.Add(progressCard);

        var buttons = new List<Button>();
        var import  = SettingsStyle.Action("\uE8B5", "Import…");
        import.Click += (_, _) => _ = GuardedAsync("import the VM", ImportVmAsync);
        buttons.Add(import);
        panel.Children.Add(SettingsStyle.Card(Row("Import a VM", VmTransferRules.ImportText, import)));
        panel.Children.Add(SettingsStyle.Group("VMs on this PC"));

        var list = new StackPanel
        {
            Spacing = 10, ChildrenTransitions = [new RepositionThemeTransition { IsStaggeringEnabled = false }],
        };
        panel.Children.Add(list);

        _refreshEmptyList = () =>
        {
            if (_emptyListHost is not { } host) return;
            if (_emptyCard is not null) list.Children.Remove(_emptyCard);
            _emptyCard = null;
            _ = GuardedAsync("read whether Hyper-V is enabled", () => ExplainEmptyListAsync(list, host));
        };

        _consumerSink.Add(snapshot =>
        {
            list.Children.Clear();
            _emptyCard     = null;
            _emptyListHost = snapshot.HyperV.Vms.Count == 0 ? snapshot.HyperV : null;
            _summaryPlaces.Clear();
            buttons.RemoveAll(b => b != import);
            var labels = HostIdentity.Labels(snapshot.HyperV.Vms.Select(v => (v.Id, v.Name)));
            foreach (var vm in snapshot.HyperV.Vms)
            {
                var export = SettingsStyle.Action("\uEDE1", "Export…");
                export.Click += (_, _) => _ = GuardedAsync($"export {vm.Name}", () => ExportVmAsync(vm));
                var files = SettingsStyle.Action("\uE8B7", "Files…");
                files.Click += (_, _) => _ = GuardedAsync($"read the files of {vm.Name}", () => MoveFilesAsync(vm));
                var compact = SettingsStyle.Action("\uE73F", "Compact…");
                compact.Click += (_, _) => _ = GuardedAsync($"read the disks of {vm.Name}", () => CompactDiskAsync(vm));
                var clone = SettingsStyle.Action("\uE8C8", "Clone empty…");
                clone.Click += (_, _) => _ = GuardedAsync($"read the settings of {vm.Name}", () => CloneEmptyAsync(vm));
                Button[] actions = [export, files, compact, clone];
                var rename = RenameButton(vm.Id, vm.Name);
                buttons.AddRange([.. actions, rename]);

                var state    = new Border { VerticalAlignment = VerticalAlignment.Center };
                var hardware = new Border { Visibility = Visibility.Collapsed };
                _summaryPlaces[vm.Id] = (state, hardware);
                list.Children.Add(VmEntry(labels.GetValueOrDefault(vm.Id) ?? vm.Name, NameLineEnd(state, rename), hardware, actions));
            }
            if (snapshot.HyperV.Vms.Count == 0)
                _ = GuardedAsync("read whether Hyper-V is enabled", () => ExplainEmptyListAsync(list, snapshot.HyperV));
            _refreshTransfer?.Invoke();
            ShowSummaries();
            _ = LoadSummariesAsync();
        });

        _refreshTransfer = () =>
        {
            progressCard.Visibility = _transfers.Status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            status.Text       = _transfers.Status;
            status.Foreground = _transfers.IsError ? AppColors.IndicatorRedBrush : normal;
            bar.Visibility    = _transfers.Busy ? Visibility.Visible : Visibility.Collapsed;
            // Copying reports a percentage; a step does not, and then the bar only shows activity.
            bar.IsIndeterminate = _transfers.Percent == 0 || _transfers.Figures?.Step is not null;
            bar.Value           = _transfers.Percent;
            figures.Show(_transfers.Figures, _transfers.Elapsed);
            cancel.Visibility = _transfers.CanCancel ? Visibility.Visible : Visibility.Collapsed;
            foreach (var button in buttons.Concat(_managedRenames)) button.IsEnabled = !_transfers.Busy;
        };
        _refreshTransfer();
        // A transfer under way must not be hidden by a group left closed.
        return Group(SettingsLayout.VmsTag, SettingsLayout.Advanced, "\uE90F", VmTransferRules.AdvancedText,
            VmTransferRules.AdvancedHelpText, panel, openNow: _transfers.Busy);
    }

    private Button RenameButton(string vmId, string vmName)
    {
        var rename = SettingsStyle.Action("\uE8AC", "Rename…");
        rename.Click += (_, _) => _ = GuardedAsync($"rename {vmName}", () => RenameVmAsync(vmId));
        return rename;
    }

    private static StackPanel NameLineEnd(params FrameworkElement[] parts)
    {
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var part in parts) end.Children.Add(part);
        return end;
    }

    /// <summary>One VM: its name with its state and Rename, its hardware, and what else can be done with it along the bottom.</summary>
    private static Border VmEntry(string name, FrameworkElement state, Border hardware, Button[] actions)
    {
        var card = new StackPanel { Spacing = 10 };
        var row = new CardButtonRow { Spacing = 8 };
        foreach (var action in actions)
        {
            action.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.Children.Add(action);
        }
        card.Children.Add(SettingsStyle.Title("\uE7F4", name, state));
        card.Children.Add(hardware);
        card.Children.Add(SettingsStyle.Divider());
        card.Children.Add(row);
        return SettingsStyle.Card(card);
    }

    private void ShowSummaries()
    {
        var hostMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        foreach (var (id, (state, hardware)) in _summaryPlaces)
        {
            var known = _summaries.TryGetValue(id, out var vm);
            state.Child         = known ? VmSummaryStrip.State(vm!.State) : null;
            hardware.Child      = known ? VmSummaryStrip.Create(VmSummaryUi.Items(vm!, Environment.ProcessorCount, hostMemory)) : null;
            hardware.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Reads every VM's hardware once, off the UI thread. A read already under way is not repeated.</summary>
    private async Task LoadSummariesAsync()
    {
        if (_summariesLoading) return;
        _summariesLoading = true;
        try
        {
            var read = await Task.Run(_transfers.Summaries.ReadAll);
            if (_closed) return;
            _summaries     = read;
            _summariesRead = DateTime.UtcNow;
            ShowSummaries();
        }
        catch (Exception ex) { AppInfo.AppendCrashLogLine("SettingsWindow", $"hardware summary: {ex}"); }
        finally { _summariesLoading = false; }
    }

    // The state and address may have changed while another window was in use.
    private void OnActivatedForSummaries(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState != WindowActivationState.Deactivated && _summaryPlaces.Count > 0
            && DateTime.UtcNow - _summariesRead > TimeSpan.FromSeconds(10))
            _ = LoadSummariesAsync();
    }

    private static string? DestinationRefusal(string path) => DestinationVolume.Refusal(path, UiActivityLog.Logger);

    /// <summary>The export destination, checked now rather than after the questions have been answered.</summary>
    /// <exception cref="VmTransferException">Nothing can be exported there.</exception>
    private static async Task<string> CheckedDestinationAsync(string typed)
    {
        var path = ExportDestination.Normalise(typed);
        return await Task.Run(() => DestinationRefusal(path)) is { } refusal ? throw new VmTransferException(refusal) : path;
    }

    private async Task ExplainEmptyListAsync(StackPanel list, HyperVInventory hyperV)
    {
        var enabled = hyperV.Readable || await Task.Run(HyperVFeature.IsEnabled);
        // A newer read may have filled the list meanwhile.
        if (_closed || list.Children.Count > 0) return;
        var vmms = _services.Monitor.State(HyperVServiceKind.VirtualMachineManagement);
        if (_vmmsStarting && vmms == HyperVServiceState.Stopped) vmms = HyperVServiceState.Starting;
        var state = VmTransferRules.EmptyListState(enabled, hyperV.Readable, hyperV.Vms.Count, vmms);
        if (VmTransferRules.EmptyListText(state) is not { } text) return;

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(SettingsStyle.Small(text));
        if (state == VmTransferRules.EmptyList.ServiceStopped)
        {
            if (_vmmsStartError is { } error)
            {
                var failed = SettingsStyle.Small($"VM management could not be started: {error}");
                failed.Foreground = AppColors.IndicatorRedBrush;
                body.Children.Add(failed);
            }
            var start = SettingsStyle.Action("\uE768", "Start");
            start.HorizontalAlignment = HorizontalAlignment.Left;
            start.Click += (_, _) => _ = GuardedAsync("start VM management", StartVmManagementAsync);
            body.Children.Add(start);
        }
        _emptyCard = SettingsStyle.Card(body);
        list.Children.Add(_emptyCard);
    }

    /// <summary>Starts VM management the way the dashboard does, and reads the VMs again once it answers.</summary>
    private async Task StartVmManagementAsync()
    {
        if (_vmmsStarting) return;
        _vmmsStarting   = true;
        _vmmsStartError = null;
        _refreshEmptyList?.Invoke();
        try
        {
            UiActivityLog.Logger.LogInformation("Settings: start service 'VM management' from the VM list");
            _vmmsStartError = await _services.StartAsync(HyperVServiceKind.VirtualMachineManagement, VmOpOrigin.Settings);
        }
        finally { _vmmsStarting = false; }
        if (_closed) return;
        _refreshEmptyList?.Invoke();
        if (_vmmsStartError is null) await ReloadVmsWhenReadableAsync();
    }

    // Raised on a background thread.
    private void OnServiceStateChanged(HyperVServiceKind kind, HyperVServiceState state)
    {
        if (kind != HyperVServiceKind.VirtualMachineManagement) return;
        _ui.TryEnqueue(() =>
        {
            if (_closed) return;
            _refreshEmptyList?.Invoke();
            if (state == HyperVServiceState.Running && _emptyListHost is not null)
                _ = GuardedAsync("read the VMs", ReloadVmsWhenReadableAsync);
        });
    }

    private async Task ReloadVmsWhenReadableAsync()
    {
        if (_vmListReloading) return;
        _vmListReloading = true;
        try
        {
            // vmms reports running a little before its WMI provider answers.
            for (var tries = 0; tries < 30 && !_closed; tries++)
            {
                if (await Task.Run(() => HostInventory.ReadHyperV().Readable)) break;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
            if (_closed) return;
            _hostReads.Invalidate();
            LoadHostInventoryAsync();
        }
        finally { _vmListReloading = false; }
    }

    /// <summary>Runs a click's work with the reporting every other button here has.</summary>
    private async Task GuardedAsync(string what, Func<Task> work)
    {
        try { await work(); }
        catch (VmTransferException ex) { if (!_closed) NativeMethods.Warn(ex.Message, AppInfo.Name); }
        catch (Exception ex)
        {
            AppInfo.AppendCrashLogLine("SettingsWindow", $"{what}: {ex}");
            if (!_closed) NativeMethods.Warn($"Could not {what}:\n\n{ex.Message}", AppInfo.Name);
        }
    }

    private Task<string?> PickFolderAsync(string title, string button, string? start = null, Func<string, string?>? refusal = null,
        nint? owner = null) =>
        FolderDialog.PickAsync(owner ?? Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id), title, button, start, refusal);

    private async Task ExportVmAsync(HostVm vm)
    {
        if (_choosing) return;
        _choosing = true;
        VmExportChoice? choice;
        try
        {
            // A VM that is not off is refused here, as a message, before any window opens.
            await Task.Run(() => _transfers.Exporter.Check(vm.Id));
            choice = await VmExportDialog.ShowAsync(this, DialogTheme, vm.Name, _exportDestination, typed => _exportDestination = typed,
                platform => Task.Run(() => VmRefusal(vm.Id, platform)), path => Task.Run(() => DestinationRefusal(path)), PickDestinationAsync);
        }
        finally { _choosing = false; }
        if (choice is null || _closed) return;
        await (choice.Platform == ExportPlatform.Proxmox
            ? ExportToProxmoxAsync(vm, choice.Destination) : ExportToHyperVAsync(vm, choice.Destination));
    }

    /// <summary>Why the VM cannot be exported for the platform as it is now, or null. BLOCKING.</summary>
    private string? VmRefusal(string vmId, ExportPlatform platform)
    {
        try
        {
            if (platform == ExportPlatform.Proxmox) _transfers.Proxmox.Check(vmId); else _transfers.Exporter.Check(vmId);
            return null;
        }
        catch (VmTransferException ex) { return ex.Message; }
    }

    private async Task<string?> PickDestinationAsync(nint owner, string typed)
    {
        // A share is not opened here: one that does not answer would hold the dialog back.
        var start = !ExportDestination.IsShare(typed) && await Task.Run(() => DestinationRefusal(typed)) is null
            ? typed : FolderDialog.ThisPc;
        return await PickFolderAsync("Choose the export destination", "Export here", start, DestinationRefusal, owner);
    }

    private async Task ExportToHyperVAsync(HostVm vm, string destination)
    {
        // Refused before anything is asked, and again by the exporter when the work starts.
        var facts  = await Task.Run(() => _transfers.Exporter.Check(vm.Id));
        var parent = await CheckedDestinationAsync(destination);

        string? password = null;
        if (facts.HasVirtualTpm && !_certificatePasswords.TryGetValue(vm.Id, out password))
        {
            if ((password = await AskNewPasswordAsync(facts.Name)) is null || _closed) return;
            _certificatePasswords[vm.Id] = password;
        }

        await _transfers.RunAsync($"Exporting {facts.Name}.",
            (progress, ct) => _transfers.Exporter.Export(vm.Id, parent, password, progress, ct),
            done => $"{facts.Name} is exported to {done.Folder}." + (done.Warning is null ? "" : $" Hyper-V added a warning: {done.Warning}"),
            cancelled: $"The export of {facts.Name} was cancelled. The unfinished files are removed.");
    }

    private async Task ExportToProxmoxAsync(HostVm vm, string destination)
    {
        var hardware = await Task.Run(() => _transfers.Proxmox.Check(vm.Id));
        var parent   = await CheckedDestinationAsync(destination);
        if (await AskProxmoxAsync(hardware) is not { } options) return;

        await _transfers.RunAsync($"Exporting {hardware.Name} for Proxmox.",
            (progress, ct) => _transfers.Proxmox.Export(vm.Id, parent, options, progress, ct),
            folder => $"{hardware.Name} is exported to {folder}. Follow {ProxmoxFiles.InstructionsName} in that folder.",
            cancelled: $"The export of {hardware.Name} was cancelled. The unfinished files are removed.");
    }

    private async Task MoveFilesAsync(HostVm vm)
    {
        // A second click while the files are read would open a second window.
        if (_choosing) return;
        _choosing = true;
        try { await AskAndMoveFilesAsync(vm); }
        finally { _choosing = false; }
    }

    private async Task AskAndMoveFilesAsync(HostVm vm)
    {
        var (files, defaultRoot) = await Task.Run(() => (_transfers.Files.Read(vm.Id), _transfers.Files.DefaultFolder()));
        if (_closed) return;
        var choice = await VmFilesDialog.ShowAsync(this, DialogTheme, files, defaultRoot,
            root => Task.Run(() => _transfers.Files.Refusal(files, root)),
            owner => PickFolderAsync("Choose where to keep the VM", "Keep it here", FolderDialog.ThisPc,
                path => ExportDestination.IsShare(path) ? "Choose a folder on a disk in this PC." : DestinationRefusal(path), owner));
        if (choice is null || _closed) return;

        if (files.State == "Running")
        {
            if (!NativeMethods.Confirm(VmStorageRules.ShutDownPrompt(files.Name), AppInfo.Name)) return;
            if (await _transfers.RunAsync($"Waiting for {files.Name} to shut down.",
                (_, ct) => _transfers.Files.ShutDown(vm.Id, ct), name => $"{name} is shut down.",
                cancelled: $"Nothing was moved. {files.Name} may still shut down.") is null) return;
        }
        await _transfers.RunAsync($"Moving the files of {files.Name}.",
            (progress, ct) => _transfers.Files.Move(vm.Id, choice.Root, choice.MakeDefault, progress, ct),
            done => done, cancelled: $"The move of {files.Name} was cancelled. Nothing was moved.");
        if (!_closed) await LoadSummariesAsync();
    }

    private async Task CompactDiskAsync(HostVm vm)
    {
        var (name, disks) = await Task.Run(() => _transfers.Compactor.Read(vm.Id));
        if (_closed) return;
        if (await CompactDiskDialog.ShowAsync(Content.XamlRoot, DialogTheme, name, disks, _compactRuns,
            (path, ct) => Task.Run(() => _transfers.Compactor.UsedSpace(path, ct))) is not { } choice) return;

        var file = Path.GetFileName(choice.Path);
        await _transfers.RunAsync($"Compacting {file}.",
            (progress, ct) => _transfers.Compactor.Compact(vm.Id, choice.Path, choice.Mode, _compactRuns.Enqueue, progress, ct),
            done => done, cancelled: $"Compacting {file} was cancelled.");
        if (!_closed) await LoadSummariesAsync();
    }

    private async Task CloneEmptyAsync(HostVm vm)
    {
        if (_choosing) return;
        _choosing = true;
        VmCloneOffer   offer;
        VmCloneChoice? choice;
        try
        {
            // A VM that cannot be cloned is refused here, as a message, before any window opens.
            offer = await Task.Run(() => _transfers.Cloner.Check(vm.Id));
            if (_closed) return;
            string? Refusal(string root) => _transfers.Cloner.FolderRefusal(offer.Source, root);
            choice = await VmCloneDialog.ShowAsync(this, DialogTheme, offer, root => Task.Run(() => Refusal(root)),
                owner => PickFolderAsync("Choose where to keep the VM", "Keep it here", FolderDialog.ThisPc, Refusal, owner));
        }
        finally { _choosing = false; }
        if (choice is null || _closed) return;

        await _transfers.RunAsync($"Cloning {offer.Source.Name} with empty disks.",
            (progress, ct) => _transfers.Cloner.Clone(vm.Id, choice.Name, choice.Root, progress, ct),
            done => string.Join(" ", done.Notes.Prepend($"{done.Name} is created with empty disks.")),
            cancelled: $"Cloning {offer.Source.Name} was cancelled. No VM was added.");
        if (!_closed) RefreshValuesFromConfig();   // the new VM belongs in the lists
    }

    private async Task RenameVmAsync(string vmId)
    {
        if (_choosing || _transfers.Busy) return;
        _choosing = true;
        VmRenameOffer   offer;
        VmRenameChoice? choice;
        try
        {
            var vmms = _services.Monitor.State(HyperVServiceKind.VirtualMachineManagement);
            if (vmms is not (HyperVServiceState.Running or HyperVServiceState.Unknown))
                throw new VmTransferException(VmTransferRules.EmptyListText(
                    VmTransferRules.EmptyListState(enabled: true, readable: false, vms: 0, vmms)) + " No VM can be renamed now.");
            offer = await Task.Run(() => _transfers.Renamer.Read(vmId));
            if (_closed) return;
            choice = await VmRenameDialog.ShowAsync(this, DialogTheme, offer);
        }
        finally { _choosing = false; }
        if (choice is null || _closed) return;

        await _transfers.RunAsync($"Renaming {offer.Name}.",
            (_, _) => _transfers.Renamer.Rename(vmId, choice.Name, choice.DisksToo, () => _config.SetVmName(vmId, choice.Name)),
            done => done, cancelled: null);
        await _refreshVms();
        if (_closed) return;
        // A read that began before the rename holds the old name.
        _hostReads.Invalidate();
        RefreshValuesFromConfig();
    }

    private async Task<ProxmoxOptions?> AskProxmoxAsync(VmHardware vm)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(DialogText(ProxmoxFiles.ExportText));
        if (vm.HasVirtualTpm) panel.Children.Add(DialogText(ProxmoxFiles.TpmWarning));

        var guest = new ComboBox { Header = "System in the VM", PlaceholderText = "Choose", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (label, value) in new[]
        {
            ("Windows 11, or Windows Server 2022 or later", ProxmoxGuest.Windows11),
            ("Windows 10, or Windows Server 2016 or 2019", ProxmoxGuest.Windows10),
            ("Linux", ProxmoxGuest.Linux),
            ("Something else", ProxmoxGuest.Other),
        }) guest.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        panel.Children.Add(guest);

        var staged = new RadioButton
        {
            Content = DialogText("VirtIO: faster. The script stops once while drivers are installed in Windows."),
            IsChecked = true,
        };
        var compatible = new RadioButton { Content = DialogText("Compatible: slower, with no driver steps. VirtIO can be set up manually later.") };
        var mode = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        mode.Children.Add(DialogText("Virtual disk and network card"));
        mode.Children.Add(staged);
        mode.Children.Add(compatible);
        panel.Children.Add(mode);

        var dialog = Dialog($"Export {vm.Name} to Proxmox", panel, "Export");
        ProxmoxGuest? Chosen() => (guest.SelectedItem as ComboBoxItem)?.Tag is ProxmoxGuest g ? g : null;
        guest.SelectionChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = Chosen() is not null;
            mode.Visibility = Chosen() is ProxmoxGuest.Windows11 or ProxmoxGuest.Windows10 ? Visibility.Visible : Visibility.Collapsed;
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary && Chosen() is { } system
            ? new ProxmoxOptions(system, staged.IsChecked == true) : null;
    }

    private async Task ImportVmAsync()
    {
        if (!await Task.Run(HyperVFeature.IsEnabled))
        {
            if (!NativeMethods.Confirm(VmTransferRules.EnableHyperVPrompt, AppInfo.Name)) return;
            if (await _transfers.RunAsync("Enabling Hyper-V. This can take several minutes.",
                (progress, _) => { HyperVFeature.Enable(progress); return VmTransferRules.RestartNeeded; },
                done => done, cancelled: null) is { } restart)
                NativeMethods.Info(restart, AppInfo.Name);
            return;
        }
        if (!await Task.Run(() => HostInventory.ReadHyperV().Readable))
            throw new VmTransferException(VmTransferRules.NotAnswering);

        if (await PickFolderAsync("Choose the exported VM's folder", "Import this") is not { } chosen) return;
        var (folder, manifest, exists, hasCertificates, defaultFolder) = await Task.Run(() =>
        {
            var export = ExportedFiles.FindExport(chosen);
            var read   = VmExportManifest.ReadFrom(export);
            return (export, read, _transfers.Importer.IsOnThisPc(read), GuardianCertificates.FilesIn(export).Count > 0,
                    _transfers.Importer.DefaultFolder());
        });

        if (await AskImportAsync(manifest, folder, defaultFolder, exists, hasCertificates) is not { } choice) return;
        var vm = await _transfers.RunAsync($"Importing {choice.Request.CopyName ?? manifest.VmName}.",
            (progress, ct) => _transfers.Importer.Import(choice.Request, choice.Password, progress, ct),
            done => string.Join(" ", done.Notes.Prepend($"{done.Name} is imported.")),
            cancelled: "The import was cancelled. No VM was added.");
        if (vm is null) return;

        if (NativeMethods.Confirm(VmTransferRules.ManagePrompt(vm.Name), AppInfo.Name))
        {
            var nic = await Task.Run(() => VmConfigUi.SeedNic(HostInventory.ReadHyperV().NicsFor(vm.Id)));
            await _managedVms.AddAsync(new DiscoveredVm(vm.Id, vm.Name, nic?.Id, nic?.Name ?? SettingsOptions.DefaultNicName));
        }
        if (!_closed) RefreshValuesFromConfig();   // the new VM belongs in the lists either way
    }

    // ── Dialogs ──────────────────────────────────────────────────────────────────

    private ElementTheme DialogTheme => (Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default;

    private ContentDialog Dialog(string title, UIElement content, string primary) => new()
    {
        XamlRoot               = Content.XamlRoot,
        Title                  = title,
        Content                = new ScrollViewer { Content = content },
        PrimaryButtonText      = primary,
        CloseButtonText        = "Cancel",
        DefaultButton          = ContentDialogButton.Primary,
        IsPrimaryButtonEnabled = false,
        RequestedTheme         = DialogTheme,
    };

    private static TextBlock DialogText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private async Task<string?> AskNewPasswordAsync(string vmName)
    {
        var first  = new PasswordBox { Header = "Password" };
        var second = new PasswordBox { Header = "The same password again" };
        var panel  = new StackPanel { Spacing = 12 };
        panel.Children.Add(DialogText(VmTransferRules.ExportPasswordText));
        panel.Children.Add(first);
        panel.Children.Add(second);

        var dialog = Dialog($"Export {vmName}", panel, "Export");
        void Check() => dialog.IsPrimaryButtonEnabled = first.Password.Length > 0 && first.Password == second.Password;
        first.PasswordChanged  += (_, _) => Check();
        second.PasswordChanged += (_, _) => Check();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? first.Password : null;
    }

    private async Task<VmImportChoice?> AskImportAsync(
        VmExportManifest manifest, string folder, string defaultFolder, bool exists, bool hasCertificates)
    {
        // A second click while the window is open would open a second window.
        if (_choosing) return null;
        _choosing = true;
        VmImportChoice? choice;
        try
        {
            choice = await VmImportDialog.ShowAsync(this, DialogTheme, manifest, folder, defaultFolder, exists,
                hasCertificates ? _certificatePasswords.GetValueOrDefault(folder) ?? "" : null,
                owner => PickFolderAsync("Choose where to keep the VM", "Keep it here", owner: owner));
        }
        finally { _choosing = false; }
        if (choice is null || _closed) return null;
        if (choice.Password is not null) _certificatePasswords[folder] = choice.Password;
        return choice;
    }
}
