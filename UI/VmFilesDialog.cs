using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

/// <param name="Root">The folder that gets a folder named after the VM.</param>
internal sealed record VmMoveChoice(string Root, bool MakeDefault);

/// <summary>Lists a VM's files and asks where to move them. A window, since a ContentDialog cannot be resized.</summary>
internal sealed partial class VmFilesDialog : Window
{
    // DIP. The window opens as wide as its longest path needs, between the last two.
    private const int MinWidth = 640, OpenAtLeast = 860, OpenAtMost = 1400;
    private const int MaxDisks = 3;
    private const int OwnerIndex = -8;   // GWLP_HWNDPARENT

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
        content.Children.Add(new ContentControl
        {
            Content = InfoButton.Title($"Files of {vm.Name}", VmStorageRules.HelpText), FontSize = 20, FontWeight = FontWeights.SemiBold,
        });
        content.Children.Add(list);
        content.Children.Add(target);
        content.Children.Add(makeDefault);
        content.Children.Add(defaultNote);
        content.Children.Add(message);

        var move    = new Button { Content = "Move", MinWidth = 120, IsEnabled = false };
        var close   = new Button { Content = "Close", MinWidth = 120 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(move);
        buttons.Children.Add(close);

        var root = new Grid { Padding = new Thickness(24, 16, 24, 20), RowSpacing = 8, RequestedTheme = theme };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(buttons, 1);
        root.Children.Add(content);
        root.Children.Add(buttons);

        Title          = $"{AppInfo.Name} — Files";
        SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
        Content        = root;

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
            try { folder = await browse(Handle(this)); }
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
        close.Click  += (_, _) => Close();
        root.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; Close(); } };

        // The app's typeface reaches the text only once it is laid out in the window.
        root.UpdateLayout();
        fitColumns();
        var presenter = Place(owner, root);

        var ownerClosing = false;
        void CloseWithOwner(object sender, WindowEventArgs e) { ownerClosing = true; Close(); }
        owner.Closed += CloseWithOwner;
        Closed += (_, _) =>
        {
            check++;
            owner.Closed -= CloseWithOwner;
            // Without this Windows may bring another app forward instead of the owner.
            presenter.IsModal = false;
            if (!ownerClosing) owner.Activate();
            _result.TrySetResult(null);
        };

        Activate();
        presenter.IsModal = true;   // holds the owner back only when set on a window that is shown
        close.Focus(FocusState.Programmatic);
    }

    /// <summary>Sizes the window to its content and centres it on its owner.</summary>
    private OverlappedPresenter Place(Window owner, Grid root)
    {
        root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width  = Math.Clamp(Math.Ceiling(root.DesiredSize.Width), OpenAtLeast, OpenAtMost);
        var height = Math.Ceiling(root.DesiredSize.Height);

        SetWindowLongPtr(Handle(this), OwnerIndex, Handle(owner));
        var presenter = OverlappedPresenter.CreateForDialog();
        AppWindow.SetPresenter(presenter);
        presenter.IsResizable = true;

        // First onto the owner's monitor, whose scale then applies.
        var (at, size) = (owner.AppWindow.Position, owner.AppWindow.Size);
        AppWindow.Move(at);
        var scale = NativeMethods.ClampRectToNearestMonitor(at.X, at.Y, size.Width, size.Height).Scale;
        AppWindow.ResizeClient(new SizeInt32((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)));
        var outer = AppWindow.Size;
        // The minimum is in pixels, so it follows the scale of the monitor.
        var minHeight = outer.Height / scale;
        void Limit(double by)
        {
            presenter.PreferredMinimumWidth  = (int)Math.Ceiling(MinWidth * by);
            presenter.PreferredMinimumHeight = (int)Math.Ceiling(minHeight * by);
        }
        Limit(scale);
        root.XamlRoot.Changed += (changed, _) => { if (changed.RasterizationScale != scale) Limit(scale = changed.RasterizationScale); };

        var fit = NativeMethods.ClampRectToNearestMonitor(at.X + (size.Width - outer.Width) / 2,
            at.Y + (size.Height - outer.Height) / 2, outer.Width, outer.Height);
        AppWindow.MoveAndResize(new RectInt32(fit.X, fit.Y, fit.W, fit.H));
        // Microsoft.UI.Windowing has a type of the same name.
        Helpers.TitleBarTheme.Apply(AppWindow, root.ActualTheme);
        return presenter;
    }

    private static nint Handle(Window window) => Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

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
