using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;

namespace HyperVManagerTray.UI;

/// <param name="Root">The folder that gets a folder named after the VM.</param>
internal sealed record VmCloneChoice(string Name, string Root);

/// <summary>Shows what a clone with empty disks gets, and asks for its name and folder.</summary>
internal sealed partial class VmCloneDialog : Window
{
    // DIP.
    private const int MinWidth = 640, OpenAtLeast = 720, OpenAtMost = 1100;

    private readonly TaskCompletionSource<VmCloneChoice?> _result = new();

    /// <param name="refusal">Why the clone cannot be kept in a folder, or null.</param>
    /// <param name="browse">Asks for a folder, in front of the window given; null when none was chosen.</param>
    /// <returns>Null when nothing is to be created.</returns>
    public static Task<VmCloneChoice?> ShowAsync(Window owner, ElementTheme theme, VmCloneOffer offer,
        Func<string, Task<string?>> refusal, Func<nint, Task<string?>> browse) =>
        new VmCloneDialog(owner, theme, offer, refusal, browse)._result.Task;

    private VmCloneDialog(Window owner, ElementTheme theme, VmCloneOffer offer,
        Func<string, Task<string?>> refusal, Func<nint, Task<string?>> browse)
    {
        var name = new TextBox
        {
            Text = VmCloneRules.DefaultName(offer.Source.Name, offer.Names), MaxLength = VmCloneRules.MaxName,
            Padding = DialogFrame.BoxPadding,
        };
        AutomationProperties.SetName(name, "Name");
        var (row, folder, pick) = DialogFrame.FolderRow(offer.Folder ?? "", @"C:\VMs", "Folder");
        var message = DialogFrame.RefusalLine();

        var content = new StackPanel { Spacing = 8 };
        foreach (var part in new UIElement[] { SettingsStyle.Group("Name"), name, SettingsStyle.Group("Folder"), row,
                     SettingsStyle.Group("Copied"), Facts(VmCloneRules.Copied(offer.Source)) })
            content.Children.Add(part);
        if (VmCloneRules.LeftOut(offer.Source) is { Count: > 0 } leftOut)
        {
            content.Children.Add(SettingsStyle.Group("Left out"));
            foreach (var line in leftOut) content.Children.Add(new TextBlock { Text = line });
        }
        content.Children.Add(SettingsStyle.Small(VmCloneRules.NoteText));
        content.Children.Add(message);

        var create = new Button { Content = "Create", MinWidth = 120, IsEnabled = false };
        var close  = new Button { Content = "Close", MinWidth = 120 };
        var root   = DialogFrame.Layout(theme, $"Clone {offer.Source.Name}", VmCloneRules.HelpText, content, create, close);

        int check = 0;
        void Show(string? text)
        {
            message.Text = text ?? "";
            ToolTipService.SetToolTip(message, text);
        }
        async Task CheckAsync(bool typing)
        {
            var mine = ++check;
            create.IsEnabled = false;
            if (typing) await Task.Delay(300);
            if (mine != check) return;

            var path = ExportDestination.Normalise(folder.Text);
            // A path that is not finished is no mistake yet.
            var unfinished = path.Length == 0 || typing && !ExportDestination.IsFullPath(path);
            string? reason;
            try { reason = VmCloneRules.NameRefusal(name.Text, offer.Names) ?? (unfinished ? null : await refusal(path)); }
            catch (Exception ex) { reason = $"The folder could not be checked: {ex.Message}"; }
            // A later choice has its own check, and a closed window has nothing to show.
            if (mine != check) return;
            Show(reason);
            create.IsEnabled = reason is null && !unfinished;
        }
        async Task BrowseAsync()
        {
            string? chosen;
            try { chosen = await browse(DialogFrame.Handle(this)); }
            catch (Exception ex) { Show($"The folder dialog did not open: {ex.Message}"); return; }
            if (chosen is not null) folder.Text = chosen;
        }
        name.TextChanged   += (_, _) => _ = CheckAsync(typing: true);
        folder.TextChanged += (_, _) => _ = CheckAsync(typing: true);
        // Only an unfinished path: a new check disables Create, and the click that took the focus may be on it.
        folder.LostFocus   += (_, _) =>
        {
            var path = ExportDestination.Normalise(folder.Text);
            if (path.Length > 0 && !ExportDestination.IsFullPath(path)) _ = CheckAsync(typing: false);
        };
        pick.Click   += (_, _) => _ = BrowseAsync();
        create.Click += (_, _) =>
        {
            _result.TrySetResult(new VmCloneChoice(name.Text.Trim(), ExportDestination.Normalise(folder.Text)));
            Close();
        };

        DialogFrame.Show(this, owner, root, "Clone", close, MinWidth, OpenAtLeast, OpenAtMost, prepare: null, closed: () =>
        {
            check++;
            _result.TrySetResult(null);
        });
        DialogFrame.StartIn(name);
        _ = CheckAsync(typing: true);
    }

    private static Grid Facts(IReadOnlyList<(string Label, string Value)> lines)
    {
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var (label, value) in lines)
        {
            var name = new TextBlock { Text = label, Opacity = 0.75 };
            var fact = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(fact, value);
            Grid.SetColumn(fact, 1);
            foreach (var part in new[] { name, fact })
            {
                Grid.SetRow(part, grid.RowDefinitions.Count);
                grid.Children.Add(part);
            }
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        return grid;
    }
}
