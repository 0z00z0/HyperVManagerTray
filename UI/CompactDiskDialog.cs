using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <summary>Shows the size of a VM's disks and asks how to compact one of them.</summary>
internal static class CompactDiskDialog
{
    /// <param name="runs">Earlier runs, oldest first.</param>
    /// <param name="usedSpace">Measures a disk, or says why it cannot be measured.</param>
    /// <returns>Null when nothing is to be compacted. No measurement is running by then.</returns>
    public static async Task<(string Path, CompactMode Mode)?> ShowAsync(XamlRoot xamlRoot, ElementTheme theme, string vmName,
        IReadOnlyList<CompactableDisk> disks, IEnumerable<CompactRun> runs, Func<string, CancellationToken, Task<UsedSpace>> usedSpace)
    {
        var disk = new ComboBox { Header = "Disk", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var d in disks)
        {
            var item = new ComboBoxItem { Content = Path.GetFileName(d.Path), Tag = d };
            ToolTipService.SetToolTip(item, d.Path);
            disk.Items.Add(item);
        }
        var fileSize = new TextBlock();
        var used     = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var capacity = new TextBlock();
        var sizes    = new Grid { ColumnSpacing = 24 };
        foreach (var (label, value) in new[] { ("File size", fileSize), ("Used space", used), ("Capacity", capacity) })
        {
            var column = new StackPanel { Spacing = 2 };
            column.Children.Add(new TextBlock { Text = label, FontSize = 12, FontWeight = SmallText.Weight, Opacity = 0.75 });
            column.Children.Add(value);
            Grid.SetColumn(column, sizes.ColumnDefinitions.Count);
            sizes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            sizes.Children.Add(column);
        }

        var mode = new ComboBox { Header = "Method", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (value, label, _) in DiskCompactRules.Modes) mode.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        // Two lines are always reserved, so the dialog keeps its height when the choice changes.
        var modeText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, FontWeight = SmallText.Weight, Opacity = 0.75, MinHeight = 34,
        };
        var log      = new StackPanel { Spacing = 2 };
        var message  = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = AppColors.IndicatorRedBrush, Visibility = Visibility.Collapsed,
        };

        var content = new StackPanel { Spacing = 10 };
        foreach (var part in new UIElement[] { disk, sizes, mode, modeText, log, message }) content.Children.Add(part);

        var dialog = new ContentDialog
        {
            XamlRoot               = xamlRoot,
            Title                  = InfoButton.Title($"Compact a disk of {vmName}", DiskCompactRules.HelpText),
            Content                = content,
            PrimaryButtonText      = "Compact",
            CloseButtonText        = "Close",
            IsPrimaryButtonEnabled = false,
            RequestedTheme         = theme,
        };

        CompactableDisk? Chosen() => (disk.SelectedItem as ComboBoxItem)?.Tag as CompactableDisk;
        var measured  = new Dictionary<string, UsedSpace>(StringComparer.OrdinalIgnoreCase);
        var cancel    = new CancellationTokenSource();
        var measuring = Task.CompletedTask;

        void Refuse(string? text, bool stops = true)
        {
            message.Text       = text ?? "";
            message.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(message, text);
            dialog.IsPrimaryButtonEnabled = (text is null || !stops) && Chosen() is not null;
        }
        void ShowRuns(string path)
        {
            log.Children.Clear();
            foreach (var run in CompactRun.Recent(runs, path))
            {
                var line = new TextBlock
                {
                    Text = run.Text, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 12, FontWeight = SmallText.Weight,
                };
                ToolTipService.SetToolTip(line, run.Text);
                log.Children.Add(line);
            }
            log.Visibility = log.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        // One disk at a time: the one before is detached first.
        async Task MeasureAsync(Task previous, CompactableDisk chosen, CancellationToken ct)
        {
            await previous;
            if (ct.IsCancellationRequested) return;
            string text;
            string? failure = null;
            try
            {
                if (!measured.TryGetValue(chosen.Path, out var space)) space = await usedSpace(chosen.Path, ct);
                if (ct.IsCancellationRequested) return;
                measured[chosen.Path] = space;
                text = space.Text;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { (text, failure) = ("Not readable", ex.Message); }
            if (ct.IsCancellationRequested) return;
            used.Text = text;
            if (failure is not null) Refuse(failure, DiskCompactRules.StopsCompacting(failure));
        }
        disk.SelectionChanged += (_, _) =>
        {
            if (Chosen() is not { } chosen) return;
            cancel.Cancel();
            cancel = new CancellationTokenSource();
            fileSize.Text = VmStorageRules.SizeText(chosen.FileSize);
            capacity.Text = chosen.Capacity is null ? "–" : VmStorageRules.SizeText(chosen.Capacity);
            used.Text     = chosen.Refusal is null ? "Measuring…" : "–";
            ToolTipService.SetToolTip(disk, chosen.Path);
            ShowRuns(chosen.Path);
            Refuse(chosen.Refusal);
            if (chosen.Refusal is null) measuring = MeasureAsync(measuring, chosen, cancel.Token);
        };
        mode.SelectionChanged += (_, _) => modeText.Text = DiskCompactRules.Modes[mode.SelectedIndex].Text;
        mode.SelectedIndex = 0;
        if (disks.Count > 0) disk.SelectedIndex = 0; else Refuse("The VM has no virtual disks.");

        var answer = await dialog.ShowAsync();
        cancel.Cancel();
        await measuring;
        return answer == ContentDialogResult.Primary && Chosen() is { } picked
            ? (picked.Path, DiskCompactRules.Modes[mode.SelectedIndex].Mode) : null;
    }
}
