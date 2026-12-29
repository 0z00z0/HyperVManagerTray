using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;

namespace HyperVManagerTray.UI;

/// <param name="Password">What was typed for the certificates; null when the export has none.</param>
internal sealed record VmImportChoice(VmImportRequest Request, string? Password);

/// <summary>Asks where to keep an imported VM, and for the certificate password when the export has one.</summary>
internal sealed partial class VmImportDialog : Window
{
    // DIP. It opens wide enough that no line wraps. Narrower, the paths are shortened.
    private const int MinWidth = 560, OpenAtLeast = 780, OpenAtMost = 1100;

    private readonly TaskCompletionSource<VmImportChoice?> _result = new();

    /// <param name="folder">The export to import.</param>
    /// <param name="defaultFolder">Where Hyper-V keeps new VMs.</param>
    /// <param name="exists">The VM is already on this PC, so it can only be imported as a copy.</param>
    /// <param name="password">What the password box holds to begin with; null when the export has no certificates.</param>
    /// <param name="browse">Asks for a folder, in front of the window given; null when none was chosen.</param>
    /// <returns>Null when nothing is to be imported.</returns>
    public static Task<VmImportChoice?> ShowAsync(Window owner, ElementTheme theme, VmExportManifest manifest, string folder,
        string defaultFolder, bool exists, string? password, Func<nint, Task<string?>> browse) =>
        new VmImportDialog(owner, theme, manifest, folder, defaultFolder, exists, password, browse)._result.Task;

    private VmImportDialog(Window owner, ElementTheme theme, VmExportManifest manifest, string folder,
        string defaultFolder, bool exists, string? password, Func<nint, Task<string?>> browse)
    {
        var content = new StackPanel { Spacing = 8 };
        TextBox? name = null;
        if (exists)
        {
            content.Children.Add(new TextBlock { Text = VmTransferRules.CopyText(manifest.VmName) });
            name = new TextBox { Header = "Name of the copy", Text = $"{manifest.VmName} copy", MaxLength = 100 };
            content.Children.Add(name);
        }

        string? ownFolder = null;
        var byDefault = new RadioButton { Content = Trimmed($"Copy to the default folder: {defaultFolder}", defaultFolder), IsChecked = true };
        var inPlace   = new RadioButton { Content = Trimmed("Use the files where they are. The VM runs from the export folder, which must stay.", null) };
        var ownText   = Trimmed("Copy to another folder", null);
        var own       = new RadioButton { Content = ownText };
        var pick      = new Button { Content = "Choose folder…", IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        var ownRow    = new Grid { ColumnSpacing = 8 };
        ownRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ownRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pick, 1);
        ownRow.Children.Add(own);
        ownRow.Children.Add(pick);
        // Radio buttons in different panels are one group only when they say so.
        byDefault.GroupName = inPlace.GroupName = own.GroupName = "ImportWhere";
        var makeDefault = new CheckBox { Content = "Use this folder for new VMs", Margin = new Thickness(28, 0, 0, 0) };

        foreach (var part in new UIElement[] { SettingsStyle.Group("Where to keep the VM"), byDefault, inPlace, ownRow, makeDefault })
            content.Children.Add(part);

        PasswordBox? secret = null;
        if (password is not null)
        {
            secret = new PasswordBox { Header = "Password chosen at export", Password = password };
            content.Children.Add(secret);
            content.Children.Add(SettingsStyle.Small(VmTransferRules.ImportPasswordText));
        }

        var import = new Button { Content = exists ? "Import as a copy" : "Import", MinWidth = 120, IsEnabled = false };
        var close  = new Button { Content = "Cancel", MinWidth = 120 };
        var root   = DialogFrame.Layout(theme, $"Import {manifest.VmName}", VmTransferRules.ImportDialogHelpText, content, import, close);

        void Check()
        {
            var isOwn   = own.IsChecked == true;
            var offered = isOwn && ownFolder is not null;
            pick.IsEnabled         = isOwn;
            makeDefault.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
            if (!offered) makeDefault.IsChecked = false;
            import.IsEnabled = (!isOwn || ownFolder is not null)
                && (secret is null || secret.Password.Length > 0)
                && (name is null || name.Text.Trim().Length > 0);
        }
        async Task BrowseAsync()
        {
            string? chosen;
            try { chosen = await browse(DialogFrame.Handle(this)); }
            catch (Exception ex) { NativeMethods.Warn($"The folder dialog did not open: {ex.Message}", AppInfo.Name); return; }
            if (chosen is null) return;
            ownFolder    = chosen;
            ownText.Text = $"Copy to another folder: {chosen}";
            ToolTipService.SetToolTip(ownText, chosen);
            Check();
        }
        foreach (var option in new[] { byDefault, inPlace, own }) option.Checked += (_, _) => Check();
        if (secret is not null) secret.PasswordChanged += (_, _) => Check();
        if (name is not null) name.TextChanged += (_, _) => Check();
        pick.Click   += (_, _) => _ = BrowseAsync();
        import.Click += (_, _) =>
        {
            var into = inPlace.IsChecked == true ? null : own.IsChecked == true ? ownFolder : defaultFolder;
            _result.TrySetResult(new VmImportChoice(
                new VmImportRequest(folder, into, name?.Text.Trim(), makeDefault.IsChecked == true), secret?.Password));
            Close();
        };

        // The tick takes its room while the size is worked out, and goes until another folder is chosen.
        DialogFrame.Show(this, owner, root, "Import", close, MinWidth, OpenAtLeast, OpenAtMost, prepare: null,
            closed: () => _result.TrySetResult(null));
        Check();
    }

    private static TextBlock Trimmed(string text, string? tooltip)
    {
        var block = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
        if (tooltip is not null) ToolTipService.SetToolTip(block, tooltip);
        return block;
    }
}
