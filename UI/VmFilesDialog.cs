using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <param name="Root">The folder that gets a folder named after the VM.</param>
internal sealed record VmMoveChoice(string Root, bool MakeDefault);

/// <summary>Lists a VM's files and asks where to move them.</summary>
internal static class VmFilesDialog
{
    private const int MaxDisks = 3;

    /// <param name="defaultRoot">Where Hyper-V keeps new VMs, or null when it does not say.</param>
    /// <param name="refusal">Why the files cannot be moved to a folder, or null.</param>
    /// <param name="browse">Asks for a folder; null when none was chosen.</param>
    /// <returns>Null when nothing is to be moved.</returns>
    public static async Task<VmMoveChoice?> ShowAsync(XamlRoot xamlRoot, ElementTheme theme, VmFiles vm, string? defaultRoot,
        Func<string, Task<string?>> refusal, Func<Task<string?>> browse)
    {
        var byDefault = new RadioButton
        {
            Content = Trimmed("Default location" + (defaultRoot is null ? "" : $": {defaultRoot}"), defaultRoot),
            IsEnabled = defaultRoot is not null,
        };
        var ownText = Trimmed("Another folder", null);
        var own     = new RadioButton { Content = ownText };
        var pick    = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Center };
        var ownRow  = new Grid { ColumnSpacing = 8 };
        ownRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ownRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pick, 1);
        ownRow.Children.Add(own);
        ownRow.Children.Add(pick);

        var makeDefault = new CheckBox { Content = "Use this location as default for new VMs", IsEnabled = false };
        var defaultNote = new TextBlock
        {
            Text = VmStorageRules.DefaultFolderText, FontSize = 12, Opacity = 0.75, Margin = new Thickness(28, -8, 0, 0),
        };
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = AppColors.IndicatorRedBrush, Visibility = Visibility.Collapsed,
        };

        var target = new StackPanel();
        // Radio buttons in different panels are one group only when they say so.
        byDefault.GroupName = own.GroupName = "MoveTarget";
        target.Children.Add(new TextBlock { Text = "Move to" });
        target.Children.Add(byDefault);
        target.Children.Add(ownRow);

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(FileList(vm));
        content.Children.Add(target);
        content.Children.Add(makeDefault);
        content.Children.Add(defaultNote);
        content.Children.Add(message);

        var dialog = new ContentDialog
        {
            XamlRoot               = xamlRoot,
            Title                  = InfoButton.Title($"Files of {vm.Name}", VmStorageRules.HelpText),
            Content                = content,
            PrimaryButtonText      = "Move",
            CloseButtonText        = "Close",
            IsPrimaryButtonEnabled = false,
            RequestedTheme         = theme,
        };

        string? chosen = null;
        int     check  = 0;
        string? Root() => byDefault.IsChecked == true ? defaultRoot : own.IsChecked == true ? chosen : null;
        void Show(string? text)
        {
            message.Text       = text ?? "";
            message.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(message, text);
        }
        async Task CheckAsync()
        {
            var mine = ++check;
            dialog.IsPrimaryButtonEnabled = false;
            makeDefault.IsEnabled = own.IsChecked == true && chosen is not null;
            if (!makeDefault.IsEnabled) makeDefault.IsChecked = false;
            var state = VmStorageRules.StateRefusal(vm.Name, vm.State);
            Show(state);
            if (state is not null || Root() is not { } root) return;

            string? reason;
            try { reason = await refusal(root); }
            catch (Exception ex) { reason = $"The folder could not be checked: {ex.Message}"; }
            // A later choice has its own check.
            if (mine != check) return;
            Show(reason);
            dialog.IsPrimaryButtonEnabled = reason is null;
        }
        async Task BrowseAsync()
        {
            string? folder;
            try { folder = await browse(); }
            catch (Exception ex) { Show($"The folder dialog did not open: {ex.Message}"); return; }
            if (folder is null) return;
            chosen       = folder;
            ownText.Text = $"Another folder: {folder}";
            ToolTipService.SetToolTip(ownText, folder);
            if (own.IsChecked == true) await CheckAsync(); else own.IsChecked = true;
        }
        byDefault.Checked += (_, _) => _ = CheckAsync();
        own.Checked       += (_, _) => _ = CheckAsync();
        pick.Click        += (_, _) => _ = BrowseAsync();
        if (defaultRoot is not null) byDefault.IsChecked = true; else await CheckAsync();

        return await dialog.ShowAsync() == ContentDialogResult.Primary && Root() is { } to
            ? new VmMoveChoice(to, makeDefault.IsChecked == true) : null;
    }

    private static Grid FileList(VmFiles vm)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        foreach (var row in VmStorageRules.Rows(vm, MaxDisks))
        {
            int line = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Trimmed(row.Label, row.Label);
            label.MaxWidth = 150;
            Put(label, line, 0);
            var path = Trimmed(row.Path, row.Details);
            path.Opacity = 0.75;
            Put(path, line, 1);
            Put(new TextBlock { Text = VmStorageRules.SizeText(row.Size), HorizontalAlignment = HorizontalAlignment.Right }, line, 2);
            if (!row.Outside) continue;
            var mark = new TextBlock { Text = "Outside", Foreground = AppColors.IndicatorOrangeBrush };
            ToolTipService.SetToolTip(mark, vm.OwnFolder is null
                ? "The VM has no folder of its own." : $"Outside the VM's own folder, {vm.OwnFolder}.");
            Put(mark, line, 3);
        }
        return grid;

        void Put(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
    }

    private static TextBlock Trimmed(string text, string? tooltip)
    {
        var block = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        if (tooltip is not null) ToolTipService.SetToolTip(block, tooltip);
        return block;
    }
}
