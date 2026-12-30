using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HyperVManagerTray.Helpers;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>The Settings tabs, which group opens, and the short lines of an (i) text.</summary>
public class SettingsLayoutTests
{
    [Fact]
    public void Tabs_come_in_the_decided_order_and_Managed_VMs_opens_first()
    {
        Assert.Equal(
            ["Managed VMs", "Network", "Remote control", "App diagnostics", "About"],
            SettingsLayout.Tabs.Select(t => t.Title));
        Assert.Equal(SettingsLayout.VmsTag, SettingsLayout.First.Tag);
    }

    [Fact]
    public void No_tab_is_called_General_Maintenance_or_MQTT()
    {
        Assert.DoesNotContain(SettingsLayout.Tabs, t => t.Title is "General" or "Maintenance" or "Adapters");
        Assert.DoesNotContain(SettingsLayout.Tabs, t => t.Title.Contains("MQTT", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Network_holds_Rules_and_Adapters_with_Rules_as_the_main_group()
    {
        var network = SettingsLayout.Tabs.Single(t => t.Tag == SettingsLayout.NetworkTag);
        Assert.Equal(["Rules", "Adapters"], network.Groups.Select(g => g.Title));
        Assert.Equal(SettingsLayout.Rules, network.Main);
    }

    [Fact]
    public void Only_the_main_group_of_each_tab_opens()
    {
        foreach (var tab in SettingsLayout.Tabs)
            foreach (var group in tab.Groups)
                Assert.Equal(group == tab.Groups[0], SettingsLayout.OpensExpanded(tab.Tag, group));
    }

    [Fact]
    public void A_chosen_state_wins_over_the_default_and_is_per_tab()
    {
        var memory = new GroupExpansion();
        Assert.True(memory.IsExpanded(SettingsLayout.VmsTag, SettingsLayout.ManagedVms));
        Assert.False(memory.IsExpanded(SettingsLayout.VmsTag, SettingsLayout.Advanced));

        memory.Set(SettingsLayout.VmsTag, SettingsLayout.ManagedVms, false);
        memory.Set(SettingsLayout.VmsTag, SettingsLayout.Advanced, true);

        Assert.False(memory.IsExpanded(SettingsLayout.VmsTag, SettingsLayout.ManagedVms));
        Assert.True(memory.IsExpanded(SettingsLayout.VmsTag, SettingsLayout.Advanced));
        Assert.True(new GroupExpansion().IsExpanded(SettingsLayout.VmsTag, SettingsLayout.ManagedVms));
    }

    [Fact]
    public void The_window_lists_the_same_tabs_in_the_same_order()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "UI", "SettingsWindow.xaml"));
        var items = Regex.Matches(xaml, "<NavigationViewItem Content=\"([^\"]+)\" Tag=\"([^\"]+)\"")
            .Select(m => (Title: m.Groups[1].Value, Tag: m.Groups[2].Value)).ToList();

        Assert.Equal(SettingsLayout.Tabs.Select(t => (t.Title, t.Tag)), items);
    }

    [Fact]
    public void A_long_info_line_breaks_at_a_space_within_the_width()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", 60));
        var lines = InfoText.Fit(text).Split('\n');

        Assert.True(lines.Length > 1);
        Assert.All(lines, l => Assert.True(l.Length <= InfoText.LineWidth, l));
        Assert.Equal(text, string.Join(' ', lines));
        Assert.Contains('\n', InfoText.Fit(string.Join(' ', Enumerable.Repeat("abcd", 18))));
    }

    [Fact]
    public void A_bullet_continues_indented_under_its_text_and_a_short_line_is_unchanged()
    {
        var bullet = "• " + string.Join(' ', Enumerable.Repeat("word", 40));
        var lines = InfoText.Fit(bullet).Split('\n');

        Assert.StartsWith("• ", lines[0]);
        Assert.All(lines.Skip(1), l => Assert.StartsWith("  w", l));
        Assert.Equal("• short\n• also short", InfoText.Fit("• short\n• also short"));
    }

    private static string RepoRoot([CallerFilePath] string thisFile = "") =>
        Path.GetDirectoryName(Path.GetDirectoryName(thisFile)!)!;
}
