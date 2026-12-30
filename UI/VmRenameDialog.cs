using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;

namespace HyperVManagerTray.UI;

/// <param name="DisksToo">The disk files named after the VM get the new name as well.</param>
internal sealed record VmRenameChoice(string Name, bool DisksToo);

/// <summary>Asks for another name for a VM, and whether its disk files follow.</summary>
internal sealed partial class VmRenameDialog : Window
{
    // DIP.
    private const int MinWidth = 520, OpenAtLeast = 600, OpenAtMost = 1000;

    private readonly TaskCompletionSource<VmRenameChoice?> _result = new();

    /// <returns>Null when the VM keeps its name.</returns>
    public static Task<VmRenameChoice?> ShowAsync(Window owner, ElementTheme theme, VmRenameOffer vm) =>
        new VmRenameDialog(owner, theme, vm)._result.Task;

    private VmRenameDialog(Window owner, ElementTheme theme, VmRenameOffer vm)
    {
        var name = new TextBox { Text = vm.Name, MaxLength = VmCloneRules.MaxName, Padding = DialogFrame.BoxPadding };
        AutomationProperties.SetName(name, "Name");
        var message = DialogFrame.RefusalLine();

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(SettingsStyle.Group("Name"));
        content.Children.Add(name);

        var disks = new CheckBox
        {
            Content = "Give the disk files the new name", IsEnabled = vm.DiskRefusal is null, IsChecked = vm.DiskRefusal is null,
        };
        var files = vm.Disks.Select(_ => new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis }).ToList();
        if (files.Count > 0)
        {
            content.Children.Add(SettingsStyle.Group("Disk files"));
            content.Children.Add(disks);
            if (vm.DiskRefusal is { } reason) content.Children.Add(SettingsStyle.Small(reason));
            var list = new StackPanel { Spacing = 4 };
            foreach (var file in files) list.Children.Add(file);
            content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 160 });
        }
        content.Children.Add(message);

        var rename = new Button { Content = "Rename", MinWidth = 120, IsEnabled = false };
        var close  = new Button { Content = "Close", MinWidth = 120 };
        var root   = DialogFrame.Layout(theme, $"Rename {vm.Name}", VmRenameRules.HelpText, content, rename, close);

        void Show()
        {
            (rename.IsEnabled, var refusal) = VmRenameRules.Check(name.Text, vm.Name, vm.Others);
            message.Text = refusal ?? "";
            ToolTipService.SetToolTip(message, refusal);

            var changes = rename.IsEnabled && disks.IsChecked == true
                ? VmRenameRules.DiskChanges(vm.Disks, vm.Name, name.Text.Trim(), vm.Beside.Contains) : [];
            for (int i = 0; i < files.Count; i++)
            {
                var path = vm.Disks[i].Path;
                files[i].Text = changes.FirstOrDefault(c => c.From == path)?.Text ?? Path.GetFileName(path);
                ToolTipService.SetToolTip(files[i], files[i].Text);
            }
        }
        void Accept()
        {
            if (!rename.IsEnabled) return;
            _result.TrySetResult(new VmRenameChoice(name.Text.Trim(), files.Count > 0 && disks.IsChecked == true));
            Close();
        }
        name.TextChanged += (_, _) => Show();
        disks.Click      += (_, _) => Show();
        name.KeyDown     += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; Accept(); } };
        rename.Click     += (_, _) => Accept();
        Show();

        DialogFrame.Show(this, owner, root, "Rename", close, MinWidth, OpenAtLeast, OpenAtMost, prepare: null,
            closed: () => _result.TrySetResult(null));
        DialogFrame.StartIn(name);
    }
}
