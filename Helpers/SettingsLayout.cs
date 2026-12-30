namespace HyperVManagerTray.Helpers;

/// <summary>The Settings tabs in the order shown, their groups, and which group opens expanded.</summary>
internal static class SettingsLayout
{
    /// <summary>A collapsible card on a tab; the key never changes, the title is only what is shown.</summary>
    internal sealed record Group(string Key, string Title);

    /// <summary>A tab; its first group is the main group.</summary>
    internal sealed record Tab(string Tag, string Title, IReadOnlyList<Group> Groups)
    {
        public Group Main => Groups[0];
    }

    public const string VmsTag = "Vms", NetworkTag = "Network", RemoteControlTag = "RemoteControl",
                        DiagnosticsTag = "Diagnostics", AboutTag = "About";

    public static readonly Group ManagedVms = new("ManagedVms", "Managed VMs");
    public static readonly Group Advanced = new("Advanced", "Advanced");
    public static readonly Group Rules = new("Rules", "Rules");
    public static readonly Group Adapters = new("Adapters", "Adapters");
    public static readonly Group RemoteControl = new("RemoteControl", "Remote control");
    public static readonly Group Logging = new("Logging", "Logging");
    public static readonly Group Configuration = new("Configuration", "Configuration");
    public static readonly Group NetworkTools = new("NetworkTools", "Network tools");
    public static readonly Group About = new("About", "About");

    public static readonly IReadOnlyList<Tab> Tabs =
    [
        new(VmsTag,           "Managed VMs",     [ManagedVms, Advanced]),
        new(NetworkTag,       "Network",         [Rules, Adapters]),
        new(RemoteControlTag, "Remote control",  [RemoteControl]),
        new(DiagnosticsTag,   "App diagnostics", [Logging, Configuration, NetworkTools]),
        new(AboutTag,         "About",           [About]),
    ];

    public static Tab First => Tabs[0];

    public static bool OpensExpanded(string tabTag, Group group) =>
        Tabs.FirstOrDefault(t => t.Tag == tabTag)?.Main == group;
}

/// <summary>What was expanded or collapsed since the window opened; in memory only.</summary>
internal sealed class GroupExpansion
{
    private readonly Dictionary<(string Tab, string Group), bool> _chosen = [];

    public bool IsExpanded(string tabTag, SettingsLayout.Group group) =>
        _chosen.TryGetValue((tabTag, group.Key), out var chosen) ? chosen : SettingsLayout.OpensExpanded(tabTag, group);

    public void Set(string tabTag, SettingsLayout.Group group, bool expanded) => _chosen[(tabTag, group.Key)] = expanded;
}
