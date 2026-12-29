using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

internal enum ExportPlatform { HyperV, Proxmox }

/// <param name="Destination">The folder that gets a folder named after the VM.</param>
internal sealed record VmExportChoice(ExportPlatform Platform, string Destination);

/// <summary>Asks which platform a VM is exported for, and where to.</summary>
internal sealed partial class VmExportDialog : Window
{
    // DIP. It opens wide enough that no line about a network path wraps, and does not get narrower.
    private const int OpenAtLeast = 720, OpenAtMost = 1100;

    private readonly TaskCompletionSource<VmExportChoice?> _result = new();

    /// <param name="destination">What the box holds to begin with.</param>
    /// <param name="typed">Told every change of the box, so it can be offered again.</param>
    /// <param name="vmRefusal">Why the VM cannot be exported for a platform, or null.</param>
    /// <param name="refusal">Why nothing can be exported to a folder, or null.</param>
    /// <param name="browse">Asks for a folder, in front of the window given and starting at a path; null when none was chosen.</param>
    /// <returns>Null when nothing is to be exported.</returns>
    public static Task<VmExportChoice?> ShowAsync(Window owner, ElementTheme theme, string vmName, string destination,
        Action<string> typed, Func<ExportPlatform, Task<string?>> vmRefusal, Func<string, Task<string?>> refusal,
        Func<nint, string, Task<string?>> browse) =>
        new VmExportDialog(owner, theme, vmName, destination, typed, vmRefusal, refusal, browse)._result.Task;

    private VmExportDialog(Window owner, ElementTheme theme, string vmName, string destination,
        Action<string> typed, Func<ExportPlatform, Task<string?>> vmRefusal, Func<string, Task<string?>> refusal,
        Func<nint, string, Task<string?>> browse)
    {
        var hyperV    = Option("Hyper-V", "A copy to import on another PC.");
        var proxmox   = Option("Proxmox", "Disks and a script for the server.");
        var platforms = new Grid { ColumnSpacing = 10 };
        foreach (var option in new[] { hyperV, proxmox })
        {
            var card = SettingsStyle.Card(option);
            card.Padding = new Thickness(0);
            // The card is larger than the button inside it, whose margin and padding are no part of the button.
            var choice = option;
            card.Tapped += (_, _) => choice.IsChecked = true;
            Grid.SetColumn(card, platforms.ColumnDefinitions.Count);
            platforms.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            platforms.Children.Add(card);
        }

        var box  = new TextBox { Text = destination, PlaceholderText = @"C:\Exports or \\server\share\Exports" };
        box.Padding = new Thickness(10, 7, 10, 5);   // centres the app's smaller type
        AutomationProperties.SetName(box, "Destination");
        var pick = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Stretch };
        var row  = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pick, 1);
        row.Children.Add(box);
        row.Children.Add(pick);

        var note = SettingsStyle.Small("");
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = AppColors.IndicatorRedBrush, MinHeight = 38,
        };

        // Room for the longest of both is always reserved, so neither moves the buttons.
        var below = new StackPanel { Spacing = 8 };
        below.Children.Add(message);
        below.Children.Add(note);

        var content = new StackPanel { Spacing = 8 };
        foreach (var part in new UIElement[] { SettingsStyle.Group("Platform"), platforms, SettingsStyle.Group("Destination"), row, below })
            content.Children.Add(part);
        var export = new Button { Content = "Export", MinWidth = 120, IsEnabled = false };
        var close  = new Button { Content = "Close", MinWidth = 120 };
        var root   = DialogFrame.Layout(theme, $"Export {vmName}", VmTransferRules.PlatformHelpText, content, export, close);

        ExportPlatform? platform = null;
        var vm    = Task.FromResult<string?>(null);
        int check = 0;
        void ShowNote(string path)
        {
            var needs = ExportDestination.Prerequisites(path, Environment.MachineName);
            note.Text = needs.Count > 0 ? "Needed for a network path:\n" + VmTransferRules.Bullets(needs) : VmTransferRules.DestinationText;
        }
        void Show(string? text)
        {
            message.Text       = text ?? "";
            message.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(message, text);
        }
        async Task CheckAsync(bool typing)
        {
            var mine = ++check;
            export.IsEnabled = false;
            var path = ExportDestination.Normalise(box.Text);
            ShowNote(path);
            if (typing) await Task.Delay(300);
            if (mine != check) return;

            string? reason;
            // A path that is not finished is no mistake yet.
            var unfinished = path.Length == 0 || typing && !ExportDestination.IsFullPath(path);
            try { reason = await vm ?? (unfinished ? null : await refusal(path)); }
            catch (Exception ex) { reason = $"The export could not be checked: {ex.Message}"; }
            // A later choice has its own check, and a closed window has nothing to show.
            if (mine != check) return;
            Show(reason);
            export.IsEnabled = reason is null && !unfinished && platform is not null;
        }
        void Choose(ExportPlatform chosen)
        {
            platform = chosen;
            vm       = vmRefusal(chosen);
            _ = CheckAsync(typing: false);
        }
        async Task BrowseAsync()
        {
            string? folder;
            try { folder = await browse(DialogFrame.Handle(this), ExportDestination.Normalise(box.Text)); }
            catch (Exception ex) { Show($"The folder dialog did not open: {ex.Message}"); return; }
            if (folder is not null) box.Text = folder;
        }
        hyperV.Checked  += (_, _) => Choose(ExportPlatform.HyperV);
        proxmox.Checked += (_, _) => Choose(ExportPlatform.Proxmox);
        box.TextChanged += (_, _) => { typed(box.Text); _ = CheckAsync(typing: true); };
        // Only an unfinished path: a new check disables Export, and the click that took the focus may be on it.
        box.LostFocus   += (_, _) =>
        {
            var path = ExportDestination.Normalise(box.Text);
            if (path.Length > 0 && !ExportDestination.IsFullPath(path)) _ = CheckAsync(typing: false);
        };
        pick.Click      += (_, _) => _ = BrowseAsync();
        export.Click    += (_, _) =>
        {
            if (platform is { } chosen) _result.TrySetResult(new VmExportChoice(chosen, box.Text));
            Close();
        };

        ShowNote(@"\\server\share");   // the longest text, which decides the size
        DialogFrame.Show(this, owner, root, "Export", close, minWidth: null, OpenAtLeast, OpenAtMost, prepare: null, closed: () =>
        {
            check++;
            _result.TrySetResult(null);
        });
        below.MinHeight   = below.ActualHeight;
        message.MinHeight = 0;
        Show(null);
        _ = CheckAsync(typing: true);
    }

    private static RadioButton Option(string name, string text)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = name });
        var caption = SettingsStyle.Small(text);
        caption.Margin = new Thickness(0);
        content.Children.Add(caption);
        var option = new RadioButton
        {
            Content = content, GroupName = "ExportPlatform", Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(12, 6, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(option, name);
        AutomationProperties.SetHelpText(option, text);
        return option;
    }
}
