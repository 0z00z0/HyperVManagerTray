using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HyperVManagerTray.Helpers;

namespace HyperVManagerTray.UI;

internal enum ExportPlatform { HyperV, Proxmox }

/// <summary>Asks which platform a VM is exported for.</summary>
internal static class ExportPlatformDialog
{
    /// <returns>Null when nothing is to be exported.</returns>
    public static async Task<ExportPlatform?> ShowAsync(XamlRoot xamlRoot, ElementTheme theme, string vmName)
    {
        var hyperV  = new RadioButton { Content = "Hyper-V" };
        var proxmox = new RadioButton { Content = "Proxmox" };
        var content = new StackPanel();
        foreach (var part in new UIElement[] { new TextBlock { Text = "Export to" }, hyperV, proxmox }) content.Children.Add(part);

        var dialog = new ContentDialog
        {
            XamlRoot               = xamlRoot,
            Title                  = InfoButton.Title($"Export {vmName}", VmTransferRules.PlatformHelpText),
            Content                = content,
            PrimaryButtonText      = "Continue",
            CloseButtonText        = "Close",
            IsPrimaryButtonEnabled = false,
            RequestedTheme         = theme,
        };
        hyperV.Checked  += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        proxmox.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;

        return await dialog.ShowAsync() != ContentDialogResult.Primary ? null
            : proxmox.IsChecked == true ? ExportPlatform.Proxmox : ExportPlatform.HyperV;
    }
}
