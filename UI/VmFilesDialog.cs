using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <param name="Root">The folder that gets a folder named after the VM.</param>
internal sealed record VmMoveChoice(string Root, bool MakeDefault);

/// <summary>Lists a VM's files and asks where to move them.</summary>
internal sealed partial class VmFilesDialog : Window
{
    // DIP. The window opens as wide as its longest path needs, between the last two.
    private const int MinWidth = 640, OpenAtLeast = 860, OpenAtMost = 1400;
    private const int MaxDisks = 3;

    private readonly TaskCompletionSource<VmMoveChoice?> _result = new();

    /// <param name="defaultRoot">Where Hyper-V keeps new VMs, or null when it does not say.</param>
    /// <param name="refusal">Why the files cannot be moved to a folder, or null.</param>
    /// <param name="browse">Asks for a folder, in front of the window given; null when none was chosen.</param>
    public static Task<VmMoveChoice?> ShowAsync(Window owner, ElementTheme theme, VmFiles vm, string? defaultRoot,
        Func<string, Task<string?>> refusal, Func<nint, Task<string?>> browse) =>
        new VmFilesDialog(owner, theme, vm, defaultRoot, refusal, browse)._result.Task;

    private VmFilesDialog(Window owner, ElementTheme theme, VmFiles vm, string? defaultRoot,
        Func<string, Task<string?>> refusal, Func<nint, Task<string?>> browse)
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
            Text = VmStorageRules.DefaultFolderText, FontSize = 12, FontWeight = SmallText.Weight, Opacity = 0.75,
            Margin = new Thickness(28, -8, 0, 0),
        };
        // Two lines are always reserved, so a refusal never moves the buttons.
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = AppColors.IndicatorRedBrush, MinHeight = 38,
        };

        var target = new StackPanel();
        // Radio buttons in different panels are one group only when they say so.
        byDefault.GroupName = own.GroupName = "MoveTarget";
        target.Children.Add(new TextBlock { Text = "Move to" });
        target.Children.Add(byDefault);
        target.Children.Add(ownRow);

        var (list, fitColumns) = FileList(vm);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(list);
        content.Children.Add(target);
        content.Children.Add(makeDefault);
        content.Children.Add(defaultNote);
        content.Children.Add(message);

        var move  = new Button { Content = "Move", MinWidth = 120, IsEnabled = false };
        var close = new Button { Content = "Close", MinWidth = 120 };
        var root  = DialogFrame.Layout(theme, $"Files of {vm.Name}", VmStorageRules.HelpText, content, move, close);

        string? chosen = null;
        int     check  = 0;
        string? Root() => byDefault.IsChecked == true ? defaultRoot : own.IsChecked == true ? chosen : null;
        void Show(string? text)
        {
            message.Text = text ?? "";
            ToolTipService.SetToolTip(message, text);
        }
        async Task CheckAsync()
        {
            var mine = ++check;
            move.IsEnabled        = false;
            makeDefault.IsEnabled = own.IsChecked == true && chosen is not null;
            if (!makeDefault.IsEnabled) makeDefault.IsChecked = false;
            var state = VmStorageRules.ChoiceRefusal(Root(), vm.Name, vm.State);
            Show(state);
            if (state is not null || Root() is not { } to) return;

            string? reason;
            try { reason = await refusal(to); }
            catch (Exception ex) { reason = $"The folder could not be checked: {ex.Message}"; }
            // A later choice has its own check, and a closed window has nothing to show.
            if (mine != check) return;
            Show(reason);
            move.IsEnabled = reason is null;
        }
        async Task BrowseAsync()
        {
            string? folder;
            try { folder = await browse(DialogFrame.Handle(this)); }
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
        move.Click += (_, _) =>
        {
            if (Root() is { } to) _result.TrySetResult(new VmMoveChoice(to, makeDefault.IsChecked == true));
            Close();
        };

        DialogFrame.Show(this, owner, root, "Files", close, MinWidth, OpenAtLeast, OpenAtMost, prepare: fitColumns, closed: () =>
        {
            check++;
            _result.TrySetResult(null);
        });
    }

    /// <returns>The list, and what sets its column widths once it is in a window, where text can be measured.</returns>
    private static (Grid List, Action FitColumns) FileList(VmFiles vm)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        for (int i = 0; i < 4; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var row in VmStorageRules.Rows(vm, MaxDisks))
        {
            int line = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Put(Trimmed(row.Label, row.Label), line, 0);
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
        return (grid, FitColumns);

        void Put(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }

        // Names and paths share a shortage by their lengths. Width to spare goes to the paths alone.
        void FitColumns()
        {
            double Widest(int column) => grid.Children.OfType<TextBlock>().Where(t => Grid.GetColumn(t) == column).Select(t =>
            {
                t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return Math.Ceiling(t.DesiredSize.Width);
            }).DefaultIfEmpty(1).Max();

            var (label, path) = (Widest(0), Widest(1));
            grid.ColumnDefinitions[0].Width    = new GridLength(label, GridUnitType.Star);
            grid.ColumnDefinitions[0].MaxWidth = label;
            grid.ColumnDefinitions[1].Width    = new GridLength(path, GridUnitType.Star);
        }
    }

    private static TextBlock Trimmed(string text, string? tooltip)
    {
        var block = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        if (tooltip is not null) ToolTipService.SetToolTip(block, tooltip);
        return block;
    }
}
