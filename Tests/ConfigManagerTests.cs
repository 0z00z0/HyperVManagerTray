using System.Text.Json;
using System.Text.Json.Serialization;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Models;
using HyperVManagerTray.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HyperVManagerTray.Tests;

/// <summary>
/// Tests for ConfigManager file-write operations.
/// Each test writes a real temp file so we exercise the actual serialisation path.
/// </summary>
public class ConfigManagerTests : IDisposable
{
    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Mirrors ConfigManager's own write options, so a temp config is byte-shaped like a real one.</summary>
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented          = true,
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters             = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// A directory of this test class's own, holding nothing but the configs it writes.
    ///
    /// <para>ConfigManager puts a <see cref="FileSystemWatcher"/> on the directory its config lives in.
    /// Pointed at the machine temp directory it also sees every other file the rest of the suite writes
    /// there, and the watcher's kernel buffer is a fixed 8 KB: on a loaded runner it overflows and the
    /// change we are waiting for is dropped, never late. No wait ceiling can recover a dropped event, so
    /// the watcher has to be given a quiet directory instead. Production already has one — the app's own
    /// %AppData% folder.</para>
    /// </summary>
    private readonly string _tempDir =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"hvmt_test_{Guid.NewGuid():N}")).FullName;

    private string WriteTempConfig(AppConfig cfg)
    {
        var path = Path.Combine(_tempDir, $"hvmt_test_{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, WriteOpts));
        return path;
    }

    private static AppConfig ReadConfig(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AppConfig>(json, ReadOpts) ?? new AppConfig();
    }

    /// <summary>Writes a raw JSON string verbatim (to simulate a hand-edited, non-canonical config).</summary>
    private string WriteRawTempConfig(string json)
    {
        var path = Path.Combine(_tempDir, $"hvmt_test_{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        _tempFiles.Add(path);
        return path;
    }

    private readonly List<string> _tempFiles = [];

    private ConfigManager MakeManager(string path)
    {
        _tempFiles.Add(path);
        return new ConfigManager(path, NullLogger<ConfigManager>.Instance);
    }

    /// <summary>The dated copies a save keeps beside a config it found unreadable.</summary>
    private static string[] BrokenCopiesOf(string configPath) =>
        Directory.GetFiles(
            Path.GetDirectoryName(configPath)!,
            $"{Path.GetFileNameWithoutExtension(configPath)}.broken-*{Path.GetExtension(configPath)}");

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); } catch { /* best-effort */ }
            try { File.Delete(f + ".tmp"); } catch { /* best-effort */ }
            try { foreach (var kept in BrokenCopiesOf(f)) File.Delete(kept); } catch { /* best-effort */ }
        }

        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
    }

    // ── AddBridgedRule ────────────────────────────────────────────────────────

    [Fact]
    public void AddBridgedRule_AppendsRuleToFile()
    {
        var initial = new AppConfig
        {
            Fallback = new FallbackAction { SwitchId = "Default Switch" }
        };
        var path = WriteTempConfig(initial);
        using var mgr = MakeManager(path);

        var rule = new NetworkRule
        {
            Name         = "Office LAN",
            Priority     = 1,
            SwitchId = "Bridged",
            TargetVmIds    = ["TestVM"],
            Conditions   = new RuleConditions { AdapterMac = "AA:BB:CC:DD:EE:FF" }
        };

        mgr.AddBridgedRule(rule);

        var saved = ReadConfig(path);
        var added = Assert.Single(saved.Rules);
        Assert.Equal("Office LAN", added.Name);
        Assert.Equal("Bridged",    added.SwitchId);
        Assert.Equal(["TestVM"],   added.TargetVmIds);
    }

    [Fact]
    public void AddBridgedRule_PreservesExistingRulesAndFallback()
    {
        var initial = new AppConfig
        {
            Rules    = [ new NetworkRule { Name = "Existing", Priority = 10, SwitchId = "OldSwitch" } ],
            Fallback = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["VM1"] }
        };
        var path = WriteTempConfig(initial);
        using var mgr = MakeManager(path);

        mgr.AddBridgedRule(new NetworkRule { Name = "New", Priority = 5, SwitchId = "Bridged" });

        var saved = ReadConfig(path);
        Assert.Equal(2, saved.Rules.Count);
        Assert.Contains(saved.Rules, r => r.Name == "Existing");
        Assert.Contains(saved.Rules, r => r.Name == "New");
        Assert.Equal("Default Switch", saved.Fallback.SwitchId);
        Assert.Equal(["VM1"],          saved.Fallback.TargetVmIds);
    }

    [Fact]
    public void AddBridgedRule_UpdatesInMemoryConfig()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.AddBridgedRule(new NetworkRule { Name = "Test", SwitchId = "Bridged" });

        Assert.Single(mgr.Current.Rules);
        Assert.Equal("Test", mgr.Current.Rules[0].Name);
    }

    // ── AddVmToConfig ─────────────────────────────────────────────────────────

    [Fact]
    public void AddVmToConfig_AddsVmToFile()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.AddVmToConfig(new DiscoveredVm(VmA, "TestVM", NicA, "Network Adapter"));

        var saved = ReadConfig(path);
        var vm = Assert.Single(saved.VirtualMachines);
        Assert.Equal(VmA,               vm.Id);
        Assert.Equal("TestVM",          vm.Name);
        Assert.Equal(NicA,              vm.NicId);
        Assert.Equal("Network Adapter", vm.NicName);
    }

    [Fact]
    public void AddVmToConfig_NoDuplicate_WhenCalledTwiceWithSameVmId()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.AddVmToConfig(new DiscoveredVm(VmA, "TestVM", null, "Network Adapter"));
        mgr.AddVmToConfig(new DiscoveredVm(VmA.ToLowerInvariant(), "Renamed", null, "Network Adapter")); // same VM ID

        var saved = ReadConfig(path);
        Assert.Single(saved.VirtualMachines);
    }

    [Fact]
    public void AddVmToConfig_TwoVmsSharingANameAreBothManaged()
    {
        // A VM is identified by its VM ID; a shared name is two VMs, not one.
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.AddVmToConfig(new DiscoveredVm(VmA, "TestVM", null, "Network Adapter"));
        mgr.AddVmToConfig(new DiscoveredVm(VmB, "TestVM", null, "Network Adapter"));

        Assert.Equal([VmA, VmB], ReadConfig(path).VirtualMachines.Select(v => v.Id));
    }

    [Fact]
    public void AddVmToConfig_BlankNicName_DefaultsToNetworkAdapter()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.AddVmToConfig(new DiscoveredVm(VmA, "MyVM", null, "   ")); // whitespace-only adapter label

        var saved = ReadConfig(path);
        Assert.Equal("Network Adapter", saved.VirtualMachines[0].NicName);
    }

    [Fact]
    public void AddVmToConfig_UpdatesInMemoryConfig()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.AddVmToConfig(new DiscoveredVm(VmA, "TestVM", null, "Network Adapter"));

        Assert.Single(mgr.Current.VirtualMachines);
        Assert.Equal(VmA, mgr.Current.VirtualMachines[0].Id);
    }

    // A stand-in rule ID, in the shape the app generates.
    private const string RuleId = "0123456789abcdef0123456789abcdef";

    // Stand-in VM and adapter IDs: GUID-shaped, since that is what Hyper-V assigns.
    private const string VmA  = "11111111-1111-1111-1111-111111111111";
    private const string VmB  = "22222222-2222-2222-2222-222222222222";
    private const string NicA = "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA";

    // ── UpdateLogLevel (issue #18) ──────────────────────────────────────────────

    [Fact]
    public void UpdateLogLevel_PersistsNewLevel()
    {
        var path = WriteTempConfig(new AppConfig { LogLevel = Microsoft.Extensions.Logging.LogLevel.Debug });
        using var mgr = MakeManager(path);

        mgr.UpdateLogLevel(Microsoft.Extensions.Logging.LogLevel.Warning);

        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, ReadConfig(path).LogLevel);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, mgr.Current.LogLevel);
    }

    [Fact]
    public void UpdateLogLevel_PreservesVmsAndRules()
    {
        var initial = new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha", NicName = "NIC 1" } ],
            Rules           = [ new NetworkRule { Name = "R", Priority = 1, SwitchId = "Bridged" } ],
            Fallback        = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] },
            LogLevel        = Microsoft.Extensions.Logging.LogLevel.Debug,
        };
        var path = WriteTempConfig(initial);
        using var mgr = MakeManager(path);

        mgr.UpdateLogLevel(Microsoft.Extensions.Logging.LogLevel.Error);

        var saved = ReadConfig(path);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, saved.LogLevel);
        Assert.Single(saved.VirtualMachines);
        Assert.Single(saved.Rules);
        Assert.Equal("Default Switch", saved.Fallback.SwitchId);
    }

    // ── SetVmBridgeLostAction (issue #18) ───────────────────────────────────────

    [Fact]
    public void SetVmBridgeLostAction_PersistsActionAndDelay()
    {
        var initial = new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ],
        };
        var path = WriteTempConfig(initial);
        using var mgr = MakeManager(path);

        mgr.SetVmBridgeLostAction("Alpha", "pause", 60);

        var vm = Assert.Single(ReadConfig(path).VirtualMachines);
        Assert.Equal("pause", vm.OnBridgeLostAction);
        Assert.Equal(60,       vm.OnBridgeLostDelaySeconds);
    }

    [Fact]
    public void SetVmBridgeLostAction_CaseInsensitiveNameMatch()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ] });
        using var mgr = MakeManager(path);

        mgr.SetVmBridgeLostAction("alpha", "save", 10);

        Assert.Equal("save", ReadConfig(path).VirtualMachines[0].OnBridgeLostAction);
    }

    [Fact]
    public void SetVmBridgeLostAction_NullAction_ClearsIt()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha", OnBridgeLostAction = "shutdown", OnBridgeLostDelaySeconds = 5 } ],
        });
        using var mgr = MakeManager(path);

        mgr.SetVmBridgeLostAction("Alpha", null, 30);

        var vm = ReadConfig(path).VirtualMachines[0];
        Assert.Null(vm.OnBridgeLostAction);
        Assert.Equal(30, vm.OnBridgeLostDelaySeconds);
    }

    [Fact]
    public void SetVmBridgeLostAction_UnknownVm_IsNoOp()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ] });
        using var mgr = MakeManager(path);

        mgr.SetVmBridgeLostAction("Missing", "pause", 10);   // must not throw or add a VM

        var saved = ReadConfig(path);
        var vm = Assert.Single(saved.VirtualMachines);
        Assert.Equal("Alpha", vm.Name);
        Assert.Null(vm.OnBridgeLostAction);
    }

    [Fact]
    public void SetVmBridgeLostAction_NegativeDelay_ClampedToDefault()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ] });
        using var mgr = MakeManager(path);

        mgr.SetVmBridgeLostAction("Alpha", "pause", -5);   // hand-edited nonsense → default 30

        Assert.Equal(30, ReadConfig(path).VirtualMachines[0].OnBridgeLostDelaySeconds);
    }

    [Fact]
    public void SetVmBridgeLostAction_HugeDelay_CappedToDayMax()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ] });
        using var mgr = MakeManager(path);

        mgr.SetVmBridgeLostAction("Alpha", "pause", 999_999);   // capped to a sane [0, 86400]

        Assert.Equal(86_400, ReadConfig(path).VirtualMachines[0].OnBridgeLostDelaySeconds);
    }

    [Fact]
    public void SetVmBridgeLostAction_DoesNotMutateLiveVmOnUnchangedNoOp()
    {
        // The live VmTarget must never be mutated in place: a no-op call leaves Current's instance
        // exactly as loaded (a failed write elsewhere can't arm a stale destructive action).
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha", OnBridgeLostAction = "pause", OnBridgeLostDelaySeconds = 30 } ],
        });
        using var mgr = MakeManager(path);
        var before = mgr.Current.VirtualMachines[0];

        mgr.SetVmBridgeLostAction("Alpha", "pause", 30);   // identical to stored → no-op

        Assert.Same(before, mgr.Current.VirtualMachines[0]);   // no reload, same instance
        Assert.Equal("pause", before.OnBridgeLostAction);
    }

    // ── SetVmNicName (issue #41) ────────────────────────────────────────────────
    // The NIC name was reachable ONLY by hand-editing config.json before this. These lock the editor's
    // contract: it persists, it round-trips an exotic hand-edited value, and — the trap this codebase has
    // been bitten by — it cannot silently drop a field it doesn't name (ConfigManager.With rebuilds the
    // WHOLE AppConfig per write, so anything omitted is serialised back as null and lost forever).

    [Fact]
    public void SetVmNic_PersistsTheName()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha" }] });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("Alpha", null, "Ethernet 2");

        Assert.Equal("Ethernet 2", Assert.Single(ReadConfig(path).VirtualMachines).NicName);
    }

    [Fact]
    public void SetVmNic_BlankRestoresTheHyperVDefault()
    {
        // An empty NIC name would match no adapter at all — worse than the default it replaced.
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha", NicName = "Ethernet 2" }],
        });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("Alpha", null, "   ");

        Assert.Equal("Network Adapter", Assert.Single(ReadConfig(path).VirtualMachines).NicName);
    }

    [Fact]
    public void SetVmNic_ExoticHandEditedValueRoundTrips()
    {
        // A VM's adapter can be renamed to anything; this app is not the authority on what Hyper-V allows.
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha" }] });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("Alpha", null, "  vNIC — LAN (2,5 Gb) ");

        Assert.Equal("vNIC — LAN (2,5 Gb)", Assert.Single(ReadConfig(path).VirtualMachines).NicName);
    }

    [Fact]
    public void SetVmNic_CaseInsensitiveNameMatch()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha" }] });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("alpha", null, "Ethernet 2");

        Assert.Equal("Ethernet 2", Assert.Single(ReadConfig(path).VirtualMachines).NicName);
    }

    [Fact]
    public void SetVmNic_UnknownVm_IsNoOp()
    {
        var path = WriteTempConfig(new AppConfig { VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha" }] });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("Missing", null, "Ethernet 2");   // must not throw or add a VM

        var vm = Assert.Single(ReadConfig(path).VirtualMachines);
        Assert.Equal("Alpha", vm.Name);
        Assert.Equal("Network Adapter", vm.NicName);
    }

    [Fact]
    public void SetVmNic_DoesNotMutateLiveVmOnUnchangedNoOp()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha", NicName = "Ethernet 2" }],
        });
        using var mgr = MakeManager(path);
        var before = mgr.Current.VirtualMachines[0];

        mgr.SetVmNic("Alpha", null, "Ethernet 2");   // identical to stored → no-op

        Assert.Same(before, mgr.Current.VirtualMachines[0]);
    }

    [Fact]
    public void SetVmNic_PreservesTheVmsOwnOtherFields()
    {
        // A NIC edit rebuilds the VmTarget — a field dropped there silently disarms (or re-arms) a
        // destructive bridge-lost action the user configured separately.
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines =
            [
                new VmTarget { Id = "Alpha", Name = "Alpha", OnBridgeLostAction = "save", OnBridgeLostDelaySeconds = 120 },
            ],
        });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("Alpha", null, "Ethernet 2");

        var vm = Assert.Single(ReadConfig(path).VirtualMachines);
        Assert.Equal("Ethernet 2", vm.NicName);
        Assert.Equal("save",       vm.OnBridgeLostAction);
        Assert.Equal(120,          vm.OnBridgeLostDelaySeconds);
    }

    [Fact]
    public void SetVmNic_PreservesOtherVmsRulesFallbackLogLevelAndWindowRect()
    {
        // The With() regression guard: every field the writer does not name must survive the write.
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha" }, new VmTarget { Id = "Beta", Name = "Beta", NicName = "Ethernet 9" }],
            Rules           = [new NetworkRule { Name = "Office", Priority = 10, SwitchId = "Bridged" }],
            Fallback        = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] },
            LogLevel        = LogLevel.Warning,
            SettingsWindowX = 100, SettingsWindowY = 200, SettingsWindowWidth = 900, SettingsWindowHeight = 700,
        });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("Alpha", null, "Ethernet 2");

        var cfg = ReadConfig(path);
        Assert.Equal("Ethernet 2", cfg.VirtualMachines[0].NicName);
        Assert.Equal("Ethernet 9", cfg.VirtualMachines[1].NicName);   // the other VM is untouched
        Assert.Equal("Office",         Assert.Single(cfg.Rules).Name);
        Assert.Equal("Default Switch", cfg.Fallback.SwitchId);
        Assert.Equal(["Alpha"],        cfg.Fallback.TargetVmIds);
        Assert.Equal(LogLevel.Warning, cfg.LogLevel);
        Assert.Equal(100, cfg.SettingsWindowX);
        Assert.Equal(200, cfg.SettingsWindowY);
        Assert.Equal(900, cfg.SettingsWindowWidth);
        Assert.Equal(700, cfg.SettingsWindowHeight);
    }

    // ── Add/RemoveVmFromConfig: the With() regression guard (issues #34 / #47) ──
    //
    // These two writers are no longer tray-only: issue #47 gives Settings its own add/remove, so both now
    // run from two surfaces. They funnel through the same With(vms:) as SetVmNicName above, and the guard
    // there is what keeps every unnamed field alive — but a writer that is reachable from a new place
    // deserves its own proof rather than inheriting one by structural argument.

    [Fact]
    public void AddVmToConfig_PreservesRulesFallbackLogLevelAndWindowRect()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha", NicName = "Ethernet 9" }],
            Rules           = [new NetworkRule { Name = "Office", Priority = 10, SwitchId = "Bridged" }],
            Fallback        = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] },
            LogLevel        = LogLevel.Warning,
            SettingsWindowX = 100, SettingsWindowY = 200, SettingsWindowWidth = 900, SettingsWindowHeight = 700,
        });
        using var mgr = MakeManager(path);

        mgr.AddVmToConfig(new DiscoveredVm("Beta", "Beta", null, "Ethernet 3"));

        var cfg = ReadConfig(path);
        Assert.Equal(["Alpha", "Beta"], cfg.VirtualMachines.Select(v => v.Name));
        Assert.Equal("Ethernet 9",     cfg.VirtualMachines[0].NicName);   // the existing VM is untouched
        Assert.Equal("Ethernet 3",     cfg.VirtualMachines[1].NicName);
        Assert.Equal("Office",         Assert.Single(cfg.Rules).Name);
        Assert.Equal("Default Switch", cfg.Fallback.SwitchId);
        Assert.Equal(["Alpha"],        cfg.Fallback.TargetVmIds);
        Assert.Equal(LogLevel.Warning, cfg.LogLevel);
        Assert.Equal(100, cfg.SettingsWindowX);
        Assert.Equal(200, cfg.SettingsWindowY);
        Assert.Equal(900, cfg.SettingsWindowWidth);
        Assert.Equal(700, cfg.SettingsWindowHeight);
    }

    [Fact]
    public void RemoveVmFromConfig_PreservesRulesFallbackLogLevelAndWindowRect()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha" }, new VmTarget { Id = "Beta", Name = "Beta", NicName = "Ethernet 9" }],
            Rules           = [new NetworkRule { Name = "Office", Priority = 10, SwitchId = "Bridged" }],
            Fallback        = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] },
            LogLevel        = LogLevel.Warning,
            SettingsWindowX = 100, SettingsWindowY = 200, SettingsWindowWidth = 900, SettingsWindowHeight = 700,
        });
        using var mgr = MakeManager(path);

        mgr.RemoveVmFromConfig("Alpha");

        var cfg = ReadConfig(path);
        Assert.Equal("Beta",           Assert.Single(cfg.VirtualMachines).Name);
        Assert.Equal("Ethernet 9",     cfg.VirtualMachines[0].NicName);   // the surviving VM keeps its fields
        Assert.Equal("Office",         Assert.Single(cfg.Rules).Name);
        Assert.Equal("Default Switch", cfg.Fallback.SwitchId);
        // Un-managing a VM must NOT quietly rewrite the rules that still name it — removing a VM from this
        // app's care is not a claim about what the user's rules should say.
        Assert.Equal(["Alpha"],        cfg.Fallback.TargetVmIds);
        Assert.Equal(LogLevel.Warning, cfg.LogLevel);
        Assert.Equal(100, cfg.SettingsWindowX);
        Assert.Equal(200, cfg.SettingsWindowY);
        Assert.Equal(900, cfg.SettingsWindowWidth);
        Assert.Equal(700, cfg.SettingsWindowHeight);
    }

    [Fact]
    public void RemoveVmFromConfig_ThenAddAgain_RoundTrips()
    {
        // The tray's Manage VMs list is a toggle, so this is its most ordinary interaction: an accidental
        // un-manage followed immediately by a re-add must land back in a sane state.
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Alpha", Name = "Alpha", NicName = "Ethernet 9" }],
        });
        using var mgr = MakeManager(path);

        mgr.RemoveVmFromConfig("Alpha");
        Assert.Empty(mgr.Current.VirtualMachines);

        mgr.AddVmToConfig(new DiscoveredVm("Alpha", "Alpha", null, "Ethernet 9"));

        var vm = Assert.Single(ReadConfig(path).VirtualMachines);
        Assert.Equal("Alpha",      vm.Name);
        Assert.Equal("Ethernet 9", vm.NicName);
    }

    // ── SaveRules (issue #23) ───────────────────────────────────────────────────

    [Fact]
    public void SaveRules_ReplacesRulesAndSanitises()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveRules(
        [
            new NetworkRule
            {
                Name          = "  Office  ",
                Priority      = -5,                       // clamped to 0
                SwitchId = "  Bridged  ",
                TargetVmIds     = ["VM1", " VM1 ", "VM2"],  // deduped + trimmed
                Conditions    = new RuleConditions { AdapterMac = "aa-bb-cc-dd-ee-ff", IpCidr = " 10.0.0.0/23 " },
            }
        ]);

        var rule = Assert.Single(ReadConfig(path).Rules);
        Assert.Equal("Office", rule.Name);
        Assert.Equal(0, rule.Priority);
        Assert.Equal("Bridged", rule.SwitchId);
        Assert.Equal(["VM1", "VM2"], rule.TargetVmIds);
        Assert.Equal("AA:BB:CC:DD:EE:FF", rule.Conditions.AdapterMac);   // canonicalised
        Assert.Equal("10.0.0.0/23", rule.Conditions.IpCidr);             // trimmed
    }

    [Fact]
    public void SaveRules_PreservesVmsFallbackAndLogLevel()
    {
        var initial = new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ],
            Fallback        = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] },
            LogLevel        = Microsoft.Extensions.Logging.LogLevel.Warning,
        };
        var path = WriteTempConfig(initial);
        using var mgr = MakeManager(path);

        mgr.SaveRules([ new NetworkRule { Name = "R", Priority = 1, SwitchId = "Bridged" } ]);

        var saved = ReadConfig(path);
        Assert.Single(saved.Rules);
        Assert.Single(saved.VirtualMachines);
        Assert.Equal("Default Switch", saved.Fallback.SwitchId);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, saved.LogLevel);
    }

    [Fact]
    public void SaveRules_EmptyList_ClearsRules()
    {
        var path = WriteTempConfig(new AppConfig
        {
            Rules = [ new NetworkRule { Name = "Old", SwitchId = "X" } ],
        });
        using var mgr = MakeManager(path);

        mgr.SaveRules([]);

        Assert.Empty(ReadConfig(path).Rules);
    }

    [Fact]
    public void SaveRules_BlankMacAndCidr_BecomeNull()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveRules(
        [
            new NetworkRule { Name = "R", SwitchId = "X", Conditions = new RuleConditions { AdapterMac = "  ", IpCidr = "" } }
        ]);

        var rule = Assert.Single(ReadConfig(path).Rules);
        Assert.Null(rule.Conditions.AdapterMac);
        Assert.Null(rule.Conditions.IpCidr);
    }

    [Fact]
    public void SaveRules_InvalidMacAndCidr_DroppedToNull()
    {
        // Persistence-boundary validation (finding 5): a malformed MAC/CIDR that reached SaveRules must
        // be dropped to null rather than written back verbatim — the round-trip guarantee CleanRule's
        // XML-doc now promises.
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveRules(
        [
            new NetworkRule
            {
                Name          = "R",
                SwitchId = "X",
                Conditions    = new RuleConditions { AdapterMac = "GG:BB:CC:DD:EE:FF", IpCidr = "10.0.0.0/99" },
            }
        ]);

        var rule = Assert.Single(ReadConfig(path).Rules);
        Assert.Null(rule.Conditions.AdapterMac);   // non-hex MAC → dropped
        Assert.Null(rule.Conditions.IpCidr);        // prefix > 32 → dropped
    }

    [Fact]
    public void SaveRules_NoChange_IsNoOpSameInstance()
    {
        var path = WriteTempConfig(new AppConfig
        {
            Rules = [ new NetworkRule { Id = RuleId, Name = "R", Priority = 1, SwitchId = "X", TargetVmIds = ["A"] } ],
        });
        using var mgr = MakeManager(path);
        var before = mgr.Current.Rules;

        // Re-saving an identical (already-clean) rule set — the same rule, by its ID — must not rewrite/reload.
        mgr.SaveRules([ new NetworkRule { Id = RuleId, Name = "R", Priority = 1, SwitchId = "X", TargetVmIds = ["A"] } ]);

        Assert.Same(before, mgr.Current.Rules);
    }

    [Fact]
    public void SaveRules_UpdatesInMemoryConfig()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveRules([ new NetworkRule { Name = "Live", Priority = 3, SwitchId = "S" } ]);

        Assert.Equal("Live", Assert.Single(mgr.Current.Rules).Name);
    }

    // ── SetFallback (issue #23) ─────────────────────────────────────────────────

    [Fact]
    public void SetFallback_PersistsSwitchAndTargets()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SetFallback(new SwitchRef("External", "External switch"), ["VM1", " vm1 ", "VM2"]);

        var fb = ReadConfig(path).Fallback;
        Assert.Equal("External", fb.SwitchId);
        Assert.Equal("External switch", fb.SwitchName);
        Assert.Equal(["VM1", "VM2"], fb.TargetVmIds);
    }

    [Fact]
    public void SetFallback_NoSwitch_KeepsCurrent()
    {
        var path = WriteTempConfig(new AppConfig
        {
            Fallback = new FallbackAction { SwitchId = "Default Switch" },
        });
        using var mgr = MakeManager(path);

        mgr.SetFallback(null, ["VM1"]);   // no switch given must not overwrite with empty

        var fb = ReadConfig(path).Fallback;
        Assert.Equal("Default Switch", fb.SwitchId);
        Assert.Equal(["VM1"], fb.TargetVmIds);
    }

    [Fact]
    public void SetFallback_NoChange_IsNoOpSameInstance()
    {
        var path = WriteTempConfig(new AppConfig
        {
            Fallback = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] },
        });
        using var mgr = MakeManager(path);
        var before = mgr.Current.Fallback;

        mgr.SetFallback(new SwitchRef("Default Switch", ""), ["Alpha"]);

        Assert.Same(before, mgr.Current.Fallback);
    }

    [Fact]
    public void SetFallback_PreservesRulesAndVms()
    {
        var initial = new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha" } ],
            Rules           = [ new NetworkRule { Name = "R", Priority = 1, SwitchId = "Bridged" } ],
        };
        var path = WriteTempConfig(initial);
        using var mgr = MakeManager(path);

        mgr.SetFallback(new SwitchRef("NewFallback", "New fallback"), []);

        var saved = ReadConfig(path);
        Assert.Equal("NewFallback", saved.Fallback.SwitchId);
        Assert.Single(saved.Rules);
        Assert.Single(saved.VirtualMachines);
    }

    // ── Hand-edited exotic config survival (issue #24) ──────────────────────────

    // A deliberately non-canonical, hand-edited config: odd indentation, upper-case enum, a rule MAC
    // without separators, rules out of priority order, a non-preset delay, and an upper-case action.
    private const string ExoticConfigJson =
        """
        {
            "logLevel": "Warning",
            "virtualMachines": [
                { "name": "Alpha", "nicName": "Network Adapter", "onBridgeLostAction": "PAUSE", "onBridgeLostDelaySeconds": 45 }
            ],
            "rules": [
                { "name": "Second", "priority": 50, "virtualSwitch": "SwitchB", "targetVms": ["Alpha"], "conditions": { "adapterMac": "aabbccddeeff" } },
                { "name": "First",  "priority": 10, "virtualSwitch": "SwitchA", "targetVms": ["Alpha"], "conditions": { "ipCidr": "10.0.0.0/23" } }
            ],
            "fallback": { "virtualSwitch": "Default Switch", "targetVms": ["Alpha"] }
        }
        """;

    [Fact]
    public void ConstructingManager_DoesNotRewriteFile()
    {
        // "Open → touch nothing → close": Load must only READ. The file bytes must be identical after a
        // manager is constructed (and disposed) over a hand-edited config — no silent normalisation.
        var path = WriteRawTempConfig(ExoticConfigJson);
        var before = File.ReadAllBytes(path);

        using (var mgr = MakeManager(path))
        {
            // Loaded correctly (case-insensitive enum, priority-sorted in memory)…
            Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, mgr.Current.LogLevel);
            Assert.Equal("First", mgr.Current.Rules[0].Name);   // sorted by priority in memory only
        }

        Assert.Equal(before, File.ReadAllBytes(path));          // …but the file on disk is byte-identical
    }

    [Fact]
    public void DeliberateEdit_PreservesOtherHandEditedValuesVerbatim()
    {
        // Changing ONE value (log level) must not canonicalise the untouched rule MAC — a hand-edited
        // "aabbccddeeff" survives verbatim because the non-rule mutators copy the loaded rules as-is.
        var path = WriteRawTempConfig(ExoticConfigJson);
        using var mgr = MakeManager(path);

        mgr.UpdateLogLevel(Microsoft.Extensions.Logging.LogLevel.Error);   // the one deliberate edit

        var saved = ReadConfig(path);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, saved.LogLevel);
        var withMac = Assert.Single(saved.Rules, r => r.Name == "Second");
        Assert.Equal("aabbccddeeff", withMac.Conditions.AdapterMac);       // untouched, not canonicalised
        var vm = Assert.Single(saved.VirtualMachines);
        Assert.Equal("PAUSE", vm.OnBridgeLostAction);                      // untouched action preserved
        Assert.Equal(45,      vm.OnBridgeLostDelaySeconds);
    }

    [Fact]
    public void NoOpSetters_OverExoticConfig_DoNotRewriteFile()
    {
        // Each mutator that detects "no change" must leave a hand-edited file byte-identical when handed
        // the already-stored values (the UI's per-control commit passes exactly these on touch-nothing).
        var path = WriteRawTempConfig(ExoticConfigJson);
        using var mgr = MakeManager(path);
        var before = File.ReadAllBytes(path);

        mgr.UpdateLogLevel(Microsoft.Extensions.Logging.LogLevel.Warning);       // same level
        mgr.SetFallback(null, mgr.Current.Fallback.TargetVmIds);                // same fallback

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ── Round-trip ────────────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_AllFieldsPreserved()
    {
        var original = new AppConfig
        {
            VirtualMachines = [ new VmTarget { Id = "Alpha", Name = "Alpha", NicName = "NIC 1" } ],
            Rules =
            [
                new NetworkRule
                {
                    Name          = "Home",
                    Priority      = 5,
                    SwitchId = "ExternalSwitch",
                    TargetVmIds     = ["Alpha"],
                    AutoStart     = true,
                    Conditions    = new RuleConditions { AdapterMac = "AA:BB:CC:DD:EE:FF", IpCidr = "192.168.1.0/24" }
                }
            ],
            Fallback = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Alpha"] }
        };

        var path = WriteTempConfig(original);
        _tempFiles.Add(path);

        var roundTripped = ReadConfig(path);

        Assert.Single(roundTripped.VirtualMachines);
        Assert.Equal("Alpha", roundTripped.VirtualMachines[0].Name);
        Assert.Equal("NIC 1", roundTripped.VirtualMachines[0].NicName);

        var rule = Assert.Single(roundTripped.Rules);
        Assert.Equal("Home",            rule.Name);
        Assert.Equal(5,                 rule.Priority);
        Assert.Equal("ExternalSwitch",  rule.SwitchId);
        Assert.Equal(["Alpha"],         rule.TargetVmIds);
        Assert.True(rule.AutoStart);
        Assert.Equal("AA:BB:CC:DD:EE:FF", rule.Conditions.AdapterMac);
        Assert.Equal("192.168.1.0/24",    rule.Conditions.IpCidr);

        Assert.Equal("Default Switch", roundTripped.Fallback.SwitchId);
        Assert.Equal(["Alpha"],        roundTripped.Fallback.TargetVmIds);
    }

    // ── SaveSettingsWindowRect (issue #31) ────────────────────────────────────

    [Fact]
    public void SaveSettingsWindowRect_WritesTheRectToConfigJson()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveSettingsWindowRect(new WindowRect(120, 80, 1000, 800));

        var saved = ReadConfig(path);
        Assert.Equal(120,  saved.SettingsWindowX);
        Assert.Equal(80,   saved.SettingsWindowY);
        Assert.Equal(1000, saved.SettingsWindowWidth);
        Assert.Equal(800,  saved.SettingsWindowHeight);
    }

    /// <summary>
    /// The rect must come back through the SAME reflection-based serializer the app uses (camelCase on
    /// write, case-insensitive on read). If a property name or its nullability drifts, restore silently
    /// falls back to the centred default and the window "forgets" its position with no error anywhere.
    /// </summary>
    [Fact]
    public void SettingsWindowRect_RoundTripsAsCamelCaseJson()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveSettingsWindowRect(new WindowRect(-1800, 40, 960, 760));

        var json = File.ReadAllText(path);
        Assert.Contains("\"settingsWindowX\": -1800", json);
        Assert.Contains("\"settingsWindowY\": 40",    json);

        // …and the live Current is refreshed from disk, not just the file.
        Assert.Equal(-1800, mgr.Current.SettingsWindowX);
        Assert.Equal(960,   mgr.Current.SettingsWindowWidth);
    }

    /// <summary>
    /// A config that predates issue #31 has no window properties at all. They must be omitted entirely
    /// (WhenWritingNull) rather than written as nulls — TryGetSavedRect reads "absent" as "never saved".
    /// </summary>
    [Fact]
    public void SettingsWindowRect_IsOmittedFromJson_WhenNeverSaved()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.UpdateLogLevel(LogLevel.Warning);

        Assert.DoesNotContain("settingsWindow", File.ReadAllText(path));
        Assert.Null(ReadConfig(path).SettingsWindowX);
    }

    /// <summary>
    /// The regression this guards: ConfigManager.With() rebuilds the WHOLE AppConfig for every write, so
    /// a field it forgets is not "left alone" — it is serialised back as null and lost for good. Before
    /// the window rect was carried through With(), merely changing the log level erased it.
    /// </summary>
    [Fact]
    public void SavingAnUnrelatedSetting_PreservesTheSettingsWindowRect()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveSettingsWindowRect(new WindowRect(120, 80, 1000, 800));

        mgr.UpdateLogLevel(LogLevel.Warning);
        mgr.AddBridgedRule(new NetworkRule { Name = "New", Priority = 5, SwitchId = "Bridged" });
        mgr.AddVmToConfig(new DiscoveredVm("Alpha", "Alpha", null, "NIC 1"));

        var saved = ReadConfig(path);
        Assert.Equal(120,  saved.SettingsWindowX);
        Assert.Equal(80,   saved.SettingsWindowY);
        Assert.Equal(1000, saved.SettingsWindowWidth);
        Assert.Equal(800,  saved.SettingsWindowHeight);
        Assert.Equal(LogLevel.Warning, saved.LogLevel);
    }

    /// <summary>
    /// Two values that must not drift on the setting that lets a release install itself.
    ///
    /// <para>It is off in a config that names it nowhere, so an existing settings document is never read
    /// as consent. And it survives every unrelated save, because <c>With</c> rebuilds the whole
    /// document: a field it failed to carry would be written back as false, so switching the setting on
    /// and then adding a VM would switch it off again with nothing said. Both failures are silent, and
    /// each one changes whether the machine replaces the application without being asked.</para>
    /// </summary>
    [Fact]
    public void InstallingUpdatesAutomatically_IsOffByDefault_AndSurvivesAnUnrelatedSave()
    {
        Assert.False(new AppConfig().InstallUpdatesAutomatically);

        var path = WriteTempConfig(new AppConfig { InstallUpdatesAutomatically = true });
        using var mgr = MakeManager(path);

        mgr.UpdateLogLevel(LogLevel.Warning);
        mgr.AddVmToConfig(new DiscoveredVm("Alpha", "Alpha", null, "NIC 1"));

        Assert.True(ReadConfig(path).InstallUpdatesAutomatically);
    }

    /// <summary>
    /// Closing Settings without moving the window must not rewrite config.json — an unchanged rect is a
    /// no-op, so a Closed handler can save unconditionally without churning the file (and without
    /// waking the file watcher on every open/close cycle).
    /// </summary>
    [Fact]
    public void SaveSettingsWindowRect_IsANoOp_WhenTheRectIsUnchanged()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        mgr.SaveSettingsWindowRect(new WindowRect(120, 80, 1000, 800));
        var afterFirst = File.GetLastWriteTimeUtc(path);

        mgr.SaveSettingsWindowRect(new WindowRect(120, 80, 1000, 800));

        Assert.Equal(afterFirst, File.GetLastWriteTimeUtc(path));
    }

    /// <summary>
    /// #31's regression test, kept at its INTENT rather than its old mechanism (issue #49). What #31
    /// actually needed was that closing the Settings window can never schedule a network re-evaluation —
    /// which can move a VM's switch. It achieved that by suppressing ConfigReloaded entirely
    /// (<c>raiseReloaded: false</c>); the event now fires for every write and carries
    /// <see cref="ConfigReloadedEventArgs.AffectsNetwork"/> instead, so the assertion moves from "the
    /// event didn't fire" to "the event said the network is not involved" — the same guarantee, made by
    /// the data instead of by a parameter each mutator had to remember to pass. Current must still be
    /// refreshed, as before.
    /// </summary>
    [Fact]
    public void SaveSettingsWindowRect_DoesNotAffectTheNetwork()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        var affected = new List<bool>();
        mgr.ConfigReloaded += (_, e) => affected.Add(e.AffectsNetwork);

        mgr.SaveSettingsWindowRect(new WindowRect(120, 80, 1000, 800));
        Assert.Equal([false], affected);
        Assert.Equal(120, mgr.Current.SettingsWindowX);

        // …while a change the NetworkMonitor actually acts on still says so.
        mgr.AddBridgedRule(new NetworkRule { Name = "R", Priority = 1, SwitchId = "Bridged" });
        Assert.Equal([false, true], affected);
    }

    // ── The config-write → network-re-evaluation fan-out (issue #49) ───────────

    /// <summary>
    /// The whole point: setting the log level must not re-evaluate the network. It used to — a full NIC
    /// enumeration plus a registry Class-key walk, on a path that reaches UpdateSwitchBindingAsync — so
    /// changing a logging preference could move a real VM's switch.
    /// </summary>
    [Fact]
    public void UpdateLogLevel_DoesNotAffectTheNetwork()
    {
        var path = WriteTempConfig(new AppConfig { LogLevel = LogLevel.Debug });
        using var mgr = MakeManager(path);

        var affected = new List<bool>();
        mgr.ConfigReloaded += (_, e) => affected.Add(e.AffectsNetwork);

        mgr.UpdateLogLevel(LogLevel.Warning);

        Assert.Equal([false], affected);          // the event fires — it just says "not your problem"
        Assert.Equal(LogLevel.Warning, mgr.Current.LogLevel);
    }

    /// <summary>The rename flow's adapter-name bookkeeping (issue #15) is likewise nothing the monitor
    /// reads — and it ran the fan-out twice per rename.</summary>
    [Fact]
    public void UpsertAdapterName_DoesNotAffectTheNetwork()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        var affected = new List<bool>();
        mgr.ConfigReloaded += (_, e) => affected.Add(e.AffectsNetwork);

        mgr.UpsertAdapterName(new AdapterNameOverride
        {
            DeviceInstanceId     = "USB\\VID_0BDA&PID_8153\\000002000000",
            OriginalFriendlyName = "Realtek USB GbE",
            CurrentFriendlyName  = "Dock LAN",
        });

        Assert.Equal([false], affected);
    }

    /// <summary>
    /// The direction that must never break. Each case changes exactly one field the NetworkMonitor reads
    /// — established by reading every <c>_config.Current</c> access it makes: AdapterMatcher.Evaluate
    /// (Rules + Fallback), ApplyAsync (VirtualMachines' NicName, and a matched rule's AutoStart/TargetVms)
    /// and ScheduleDisconnectActions (VirtualMachines' bridge-lost action, which can pause/save/shut down
    /// a VM). Every one MUST re-evaluate. A false here is not a performance regression — it is a VM left
    /// on the wrong switch, or none, with nothing said.
    /// </summary>
    [Theory]
    [MemberData(nameof(NetworkRelevantEdits))]
    public void AffectsNetwork_IsTrue_ForEveryFieldTheMonitorConsumes(string _, AppConfig before, AppConfig after)
        => Assert.True(ConfigManager.AffectsNetwork(before, after));

    public static TheoryData<string, AppConfig, AppConfig> NetworkRelevantEdits()
    {
        static AppConfig Base() => new()
        {
            VirtualMachines = [new VmTarget { Id = "Dev", Name = "Dev", NicName = "Network Adapter",
                                              OnBridgeLostAction = "pause", OnBridgeLostDelaySeconds = 30 }],
            Rules           = [new NetworkRule { Name = "Office", Priority = 1, SwitchId = "Bridged",
                                                 TargetVmIds = ["Dev"], AutoStart = false,
                                                 Conditions = new RuleConditions { IpCidr = "10.0.0.0/24" } }],
            Fallback        = new FallbackAction { SwitchId = "Default Switch", TargetVmIds = ["Dev"] },
        };

        static AppConfig With(Action<AppConfig> edit) { var c = Base(); edit(c); return c; }

        return new TheoryData<string, AppConfig, AppConfig>
        {
            // ── Rules: AdapterMatcher.Evaluate walks these to pick the switch ──
            { "rule added",        Base(), With(c => c.Rules.Add(new NetworkRule { Name = "Home", Priority = 2, SwitchId = "Bridged2" })) },
            { "rule removed",      Base(), With(c => c.Rules.Clear()) },
            { "rule name",         Base(), With(c => c.Rules[0].Name = "Office2") },
            { "rule priority",     Base(), With(c => c.Rules[0].Priority = 5) },
            { "rule switch",       Base(), With(c => c.Rules[0].SwitchId = "Bridged2") },
            // AutoStart and TargetVms START VMs — ApplyAsync reads both off the matched rule.
            { "rule autostart",    Base(), With(c => c.Rules[0].AutoStart = true) },
            { "rule target VMs",   Base(), With(c => c.Rules[0].TargetVmIds = ["Dev", "Build"]) },
            { "rule CIDR",         Base(), With(c => c.Rules[0].Conditions!.IpCidr = "192.168.1.0/24") },
            { "rule MAC",          Base(), With(c => c.Rules[0].Conditions!.AdapterMac = "AA:BB:CC:DD:EE:FF") },

            // ── Fallback: the other half of Evaluate ──
            { "fallback switch",   Base(), With(c => c.Fallback.SwitchId = "NAT Switch") },
            { "fallback targets",  Base(), With(c => c.Fallback.TargetVmIds = ["Dev", "Build"]) },

            // ── VirtualMachines: ApplyAsync binds vm.NicName; ScheduleDisconnectActions can stop the VM ──
            { "VM added",          Base(), With(c => c.VirtualMachines.Add(new VmTarget { Id = "Build", Name = "Build", NicName = "Network Adapter" })) },
            { "VM removed",        Base(), With(c => c.VirtualMachines.Clear()) },
            // The one the issue calls out by name: a NIC-name edit changes what ApplySwitchAsync binds.
            { "VM NIC name",       Base(), With(c => c.VirtualMachines[0].NicName = "Network Adapter 2") },
            // What ApplySwitchAsync actually finds the adapter by.
            { "VM NIC ID",         Base(), With(c => c.VirtualMachines[0].NicId = "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA") },
            { "rule ID",           Base(), With(c => c.Rules[0].Id = "0123456789abcdef0123456789abcdef") },
            { "VM bridge-lost",    Base(), With(c => c.VirtualMachines[0].OnBridgeLostAction = "shutdown") },
            { "VM bridge delay",   Base(), With(c => c.VirtualMachines[0].OnBridgeLostDelaySeconds = 5) },
        };
    }

    /// <summary>A renamed VM keeps its settings and its switch: a re-evaluation would end a manual override.</summary>
    [Fact]
    public void SetVmName_ChangesTheLabelAlone_AndDoesNotAffectTheNetwork()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "A", Name = "Old", NicId = "N", OnBridgeLostAction = "save" }, new VmTarget { Id = "B", Name = "Old" }],
        });
        using var mgr = MakeManager(path);
        var affected = new List<bool>();
        mgr.ConfigReloaded += (_, e) => affected.Add(e.AffectsNetwork);

        mgr.SetVmName("a", "New");
        mgr.SetVmName("Missing", "New");

        Assert.Equal([false], affected);
        Assert.Equal([("A", "New", "N", "save"), ("B", "Old", null, null)],
            ReadConfig(path).VirtualMachines.Select(v => (v.Id, v.Name, v.NicId, v.OnBridgeLostAction)));
    }

    /// <summary>An identical config is not a change — the only case that may legitimately skip.</summary>
    [Fact]
    public void AffectsNetwork_IsFalse_ForAnIdenticalConfig()
    {
        var a = new AppConfig { Rules = [new NetworkRule { Name = "R", Priority = 1, SwitchId = "S" }] };
        var b = new AppConfig { Rules = [new NetworkRule { Name = "R", Priority = 1, SwitchId = "S" }] };
        Assert.False(ConfigManager.AffectsNetwork(a, b));
    }

    /// <summary>
    /// The tripwire, and the most important test here. It fails the moment ANY property is added to
    /// <see cref="AppConfig"/>, forcing whoever adds it to decide — in
    /// <see cref="ConfigManager.NonNetworkProperties"/> and here — whether the NetworkMonitor reads it.
    ///
    /// <para>Both sides are asserted on purpose. Asserting only the network set would let a new field be
    /// waved through by dropping it into the exclusion list, which is exactly the decision that must not
    /// be made silently: an unclassified field excluded by accident is a change the monitor never
    /// re-evaluates for, and that failure is invisible until a VM has no network.</para>
    /// </summary>
    [Fact]
    public void NonNetworkProperties_ClassifiesEveryAppConfigProperty()
    {
        var all = typeof(AppConfig).GetProperties()
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))
            .OrderBy(n => n, StringComparer.Ordinal);

        // Read by the NetworkMonitor (transitively) — so a change to any of these must re-evaluate.
        string[] network = ["fallback", "identifiedVms", "ruleSwitches", "rules", "virtualMachines"];

        Assert.Equal(
            network.Concat(ConfigManager.NonNetworkProperties).OrderBy(n => n, StringComparer.Ordinal),
            all);
    }

    /// <summary>
    /// A hand-edit to config.json is classified by the same rule as an in-app write — the debounced
    /// watcher path raises the same event. Editing <c>logLevel</c> by hand must no more move a VM's
    /// switch than the Settings combo that writes the same field.
    /// </summary>
    [Fact]
    public async Task FileEdit_RaisesConfigReloaded_ClassifiedLikeAnInAppWrite()
    {
        var path = WriteTempConfig(new AppConfig { LogLevel = LogLevel.Debug });
        using var mgr = MakeManager(path);

        var affected = new List<bool>();
        using var seen = new SemaphoreSlim(0);
        mgr.ConfigReloaded += (_, e) => { affected.Add(e.AffectsNetwork); seen.Release(); };

        // A cosmetic hand-edit…
        File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig { LogLevel = LogLevel.Error }, WriteOpts));
        Assert.True(await seen.WaitAsync(TimeSpan.FromSeconds(10)), "the file watcher never fired");
        Assert.Equal([false], affected);

        // …and one the monitor must act on.
        File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig
        {
            LogLevel = LogLevel.Error,
            Rules    = [new NetworkRule { Name = "Office", Priority = 1, SwitchId = "Bridged" }],
        }, WriteOpts));
        Assert.True(await seen.WaitAsync(TimeSpan.FromSeconds(10)), "the file watcher never fired");
        Assert.Equal([false, true], affected);
    }

    // ── Load outcome (issue #39) ──────────────────────────────────────────────

    /// <summary>A normal load reports what it read, so a caller can tell the user.</summary>
    [Fact]
    public void Load_Valid_ReportsRuleAndVmCounts()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "A", Name = "A", NicName = "Network Adapter" },
                               new VmTarget { Id = "B", Name = "B", NicName = "Network Adapter" }],
            Rules           = [new NetworkRule { Name = "R1", Priority = 1, SwitchId = "Bridged" }],
        });
        using var mgr = MakeManager(path);

        var outcome = mgr.Load();

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.RuleCount);
        Assert.Equal(2, outcome.VmCount);
        Assert.Null(outcome.Error);
        Assert.Same(outcome, mgr.LastLoad);
    }

    /// <summary>
    /// A malformed hand-edit must be REPORTED (not just logged), and must leave the last good config
    /// live — the user's rules keep working while the file is broken.
    /// </summary>
    [Fact]
    public void Load_BrokenJson_ReportsFailureAndKeepsThePreviousConfig()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "Original", Name = "Original", NicName = "Network Adapter" }],
        });
        using var mgr = MakeManager(path);
        Assert.True(mgr.LastLoad.Succeeded);

        File.WriteAllText(path, "{ \"virtualMachines\": [ { \"name\": \"Broken\" ");   // truncated JSON
        var outcome = mgr.Load();

        Assert.False(outcome.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Error));
        Assert.False(mgr.LastLoad.Succeeded);
        // The previous config is untouched — not emptied, not half-parsed.
        Assert.Equal("Original", Assert.Single(mgr.Current.VirtualMachines).Name);
    }

    /// <summary>
    /// The regression guard for the whole issue, spanning the real load and the UI contract: a load
    /// that failed must not be renderable as a successful reload by ANY of the surfaces. If this ever
    /// fails, Settings → "Reload config from disk" can once again re-draw the stale config and let the
    /// user believe their broken edit took effect.
    /// </summary>
    [Fact]
    public void Load_BrokenJson_CanNeverBeReportedAsASuccessfulReload()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        File.WriteAllText(path, "this is not json at all");
        var outcome = mgr.Load();

        Assert.Null(ConfigLoadUi.SuccessMessage(outcome));           // no "Reloaded — n rules…" sentence
        Assert.False(ConfigLoadUi.ShouldRebuildFromConfig(outcome)); // Settings must not re-render
        Assert.NotNull(ConfigLoadUi.FailureMessage(outcome));        // it must say something instead
        Assert.Contains("still active", ConfigLoadUi.FailureMessage(outcome)!);
    }

    /// <summary>A missing file is a failure like any other — reported, never silently defaulted.</summary>
    [Fact]
    public void Load_MissingFile_ReportsFailure()
    {
        var path = WriteTempConfig(new AppConfig());
        using var mgr = MakeManager(path);

        File.Delete(path);

        Assert.False(mgr.Load().Succeeded);
    }

    // ── Concurrency: a mutator's snapshot must be built inside the save lock ──────────────

    /// <summary>
    /// An ILogger that runs a callback the first time it logs a message containing a given fragment.
    /// The hook that makes the lost-update below DETERMINISTIC rather than a timing lottery: ConfigManager
    /// logs its success line inside the save lock, after the file is written but BEFORE the read-back
    /// updates <c>_config</c> — which is precisely the window in which another thread's snapshot of
    /// <c>_config</c> is stale. Nothing production-only is exposed to arrange it; the logger is a normal
    /// constructor dependency.
    /// </summary>
    private sealed class HookLogger(string fragment, Action hook) : ILogger
    {
        private int _fired;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains(fragment, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _fired, 1) == 0)
                hook();
        }
    }

    /// <summary>
    /// The lost update the #31 review found: a cosmetic write silently eating a functional one.
    ///
    /// <para>Every mutator builds its whole-config snapshot with <c>With(...)</c>, i.e. by READING the
    /// live config; the file is then written wholesale. Build that snapshot before taking the save lock
    /// and two mutators become a read-modify-write race in which the loser writes its stale copy of every
    /// field it did not touch back over the winner's work. Here: the user retypes a VM's NIC name and
    /// closes the Settings window, so <c>SetVmNicName</c> (thread pool, from LostFocus) and
    /// <c>SaveSettingsWindowRect</c> (UI thread, from OnClosed) overlap, and the window rect — which
    /// cannot fail and which nobody is watching — reverts the NIC edit on disk. No error, nothing said,
    /// and the VM silently stops being reconnected, which is the failure #41 exists to fix.</para>
    ///
    /// <para>The interleaving is forced, not raced: the rect save is launched from inside the NIC save's
    /// own lock (via the success-log hook), at the one moment when <c>_config</c> is still stale. With
    /// the snapshot built outside the lock the rect save reads that stale config and this test fails on
    /// the NIC assert; with it built inside, the rect save blocks until the NIC save has completed and
    /// reads what it wrote.</para>
    /// </summary>
    [Fact]
    public async Task SaveSettingsWindowRect_CannotClobberAConcurrentNicEdit()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        _tempFiles.Add(path);

        ConfigManager? mgr = null;
        Task? rectSave = null;

        // Fires inside SetVmNic's lock: file written, _config NOT yet reloaded.
        var logger = new HookLogger("Network adapter for VM 'vm1'", () =>
        {
            rectSave = Task.Run(() => mgr!.SaveSettingsWindowRect(new WindowRect(10, 20, 900, 700)));
            // Long enough for the rect save to reach its snapshot/lock. If it snapshots here it snapshots
            // a config that still says "Network Adapter" — and then writes that back.
            Thread.Sleep(250);
        });

        using (mgr = new ConfigManager(path, logger))
        {
            mgr.SetVmNic("vm1", null, "Ethernet 2");
            await rectSave!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var onDisk = ReadConfig(path);
        Assert.Equal("Ethernet 2", Assert.Single(onDisk.VirtualMachines).NicName);   // the edit survived
        Assert.Equal(900, onDisk.SettingsWindowWidth);                               // and so did the rect
    }

    // ── Issue #39: the broken-config balloon must re-arm after ANY successful load ────────

    /// <summary>
    /// Waits for <paramref name="condition"/>, polling — the FileSystemWatcher + 500 ms debounce is real
    /// here, so these two announcements are driven the way the app drives them.
    /// </summary>
    private static bool WaitFor(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }

    /// <summary>
    /// "Say it once" must not become "say it once, ever".
    ///
    /// <para>The say-it-once latch was set on a failed debounced load and re-armed ONLY there. But
    /// <c>SaveAndReload</c> pauses the watcher, writes a valid file and calls <c>Load()</c> directly:
    /// that load succeeds and the paused watcher never ticks, so the latch stayed set. Sequence:
    /// the user breaks config.json by hand (balloon — correct); the user then changes anything at all
    /// in the app, even just moving the Settings window and closing it; the user breaks the file again —
    /// and now NOTHING is said. The app runs on rules the user never wrote and reports nothing, which is
    /// exactly the issue #39 defect the latch exists to fix.</para>
    ///
    /// <para>Fixing it in <c>Load</c> — the one place every successful load flows through — is what makes
    /// this hold for the debounce tick, the Reload button and every in-app save alike.</para>
    /// </summary>
    [Fact]
    public void ABrokenConfigIsAnnouncedAgainAfterAnInAppSaveSucceeded()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        _tempFiles.Add(path);

        using var mgr = new ConfigManager(path, NullLogger<ConfigManager>.Instance);
        int announced = 0;
        mgr.ConfigLoadFailed += (_, _) => Interlocked.Increment(ref announced);

        // 1. The user breaks the file by hand. The watcher notices; this is announced.
        File.WriteAllText(path, "{ this is not json");
        Assert.True(WaitFor(() => Volatile.Read(ref announced) == 1), "the first breakage was never announced");

        // 2. The user does something ordinary in the app. This writes a VALID file from the last good
        //    config and reloads it directly — with the watcher paused, so no tick follows.
        mgr.SaveSettingsWindowRect(new WindowRect(10, 20, 900, 700));
        Assert.True(mgr.LastLoad.Succeeded, "the in-app save should have left a good config loaded");

        // 3. The user breaks it again. This is NEWS: it must be announced again.
        File.WriteAllText(path, "{ broken all over again — and then some");
        Assert.True(WaitFor(() => Volatile.Read(ref announced) == 2),
            "the second breakage was never announced — the say-it-once latch is stuck set, so the app is "
            + "running on a config the user did not write and telling nobody");
    }

    // ── An interrupted write must not be able to truncate config.json ─────────────────────

    /// <summary>
    /// A save that cannot be completed leaves the previous config whole, and leaves no half-written temp
    /// file beside it for the next write to trip over. This is the property that makes an interrupted
    /// write survivable: config.json is replaced by renaming a fully-written sibling over it, never
    /// truncated and refilled in place.
    ///
    /// <para><b>How the interruption is forced, and why it discriminates.</b> A handle is held on
    /// config.json permitting WRITE but not DELETE. That asymmetry is the whole test: an in-place
    /// <c>File.WriteAllText</c> can still open the file under those terms and truncates it immediately,
    /// destroying the previous config before it writes a byte; a rename onto the same file cannot proceed
    /// at all, and fails having touched nothing. So the previous config is only still here at the end if
    /// the new one was staged in a sibling first — this test goes red on a direct write, at the comparison
    /// below, which is exactly the defect it exists for.</para>
    /// </summary>
    [Fact]
    public void AWriteThatCannotCompleteLeavesThePreviousConfigIntact()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        using var mgr = MakeManager(path);

        var before = File.ReadAllBytes(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            // Which exception the OS raises for the blocked rename is not the property under test; that
            // the file survives it is. A direct write raises nothing here and still destroys the file.
            try { mgr.SetVmNic("vm1", null, "Ethernet 2"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".tmp"),
                     "a half-written temp config was left beside config.json");
    }

    // ── A config that never loaded must never be saved over ───────────────────────────────

    /// <summary>
    /// A file that exists but has never parsed is the user's config with a typo in it, and <c>_config</c>
    /// is still the EMPTY default the failed load left untouched. Writing is whole-document, so one
    /// ordinary save — closing the Settings window is enough — would put that blank config on disk over
    /// every rule and VM the user has. The save must be refused, and said so rather than silently skipped.
    /// </summary>
    [Fact]
    public void ASaveIsRefusedWhenTheConfigHasNeverLoaded()
    {
        var path   = WriteRawTempConfig("{ \"virtualMachines\": [ this was hand-edited badly");
        var before = File.ReadAllBytes(path);

        using var mgr = new ConfigManager(path, NullLogger<ConfigManager>.Instance);
        Assert.False(mgr.LastLoad.Succeeded, "the broken file should not have loaded");

        Exception? refusal = null;
        try { mgr.SaveSettingsWindowRect(new WindowRect(10, 20, 900, 700)); }
        catch (Exception ex) { refusal = ex; }

        // Asserted BEFORE the refusal itself: losing the file is the damage, and a mutation that removes
        // the guard should fail here — naming the destroyed config — rather than on a missing exception.
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.IsType<InvalidOperationException>(refusal);
    }

    /// <summary>
    /// The refusal is "has never loaded", NOT "the last load failed", and the difference is load-bearing:
    /// an app running on a good config must still be able to write it back over a file the user has since
    /// broken by hand. That self-heal is what
    /// <see cref="ABrokenConfigIsAnnouncedAgainAfterAnInAppSaveSucceeded"/> depends on, and gating on the
    /// last outcome instead would silently disable it.
    /// </summary>
    [Fact]
    public void ASaveStillProceedsAfterAGoodLoadIsFollowedByABrokenOne()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        using var mgr = MakeManager(path);

        File.WriteAllText(path, "{ broken by hand");
        Assert.False(mgr.Load().Succeeded);   // forced directly — no watcher, no debounce

        mgr.SetVmNic("vm1", null, "Ethernet 2");

        Assert.Equal("Ethernet 2", Assert.Single(ReadConfig(path).VirtualMachines).NicName);
    }

    // ── A broken config is kept before it is written over ─────────────────────────────────

    /// <summary>
    /// The self-heal above is right, but it destroys whatever the user was in the middle of writing — a
    /// typo in an hour of rules is still an hour of rules. Keep a dated copy first, so the edit is
    /// recoverable.
    /// </summary>
    [Fact]
    public void AnUnreadableConfigIsKeptBeforeTheSelfHealWritesOverIt()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        using var mgr = MakeManager(path);

        const string handEdit = "{ \"virtualMachines\": [ { \"name\": \"vm1\", oops";
        File.WriteAllText(path, handEdit);
        Assert.False(mgr.Load().Succeeded);

        mgr.SetVmNic("vm1", null, "Ethernet 2");

        var kept = Assert.Single(BrokenCopiesOf(path));
        Assert.Equal(handEdit, File.ReadAllText(kept));                  // the user's edit is recoverable
        Assert.Equal("Ethernet 2", Assert.Single(ReadConfig(path).VirtualMachines).NicName);
    }

    /// <summary>
    /// The copy is kept only for a file nobody can read. An ordinary save replaces contents that are
    /// already loaded and therefore not lost, so keeping one would just litter the data directory.
    /// </summary>
    [Fact]
    public void AnOrdinarySaveOverAValidConfigKeepsNoCopy()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        using var mgr = MakeManager(path);

        mgr.SetVmNic("vm1", null, "Ethernet 2");

        Assert.Empty(BrokenCopiesOf(path));
    }

    /// <summary>
    /// The kept copies are capped, so a config left broken across many saves cannot fill the data
    /// directory without bound — and it is the NEWEST that survive the pruning.
    /// </summary>
    [Fact]
    public void TheKeptCopiesArePrunedToTheNewest()
    {
        var path = WriteTempConfig(new AppConfig
        {
            VirtualMachines = [new VmTarget { Id = "vm1", Name = "vm1", NicName = "Network Adapter" }],
        });
        using var mgr = MakeManager(path);

        var dir  = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);

        // Stamped older than anything this save can produce, so the survivors are identifiable.
        for (int i = 1; i <= ConfigManager.KeptBrokenCopies + 3; i++)
            File.WriteAllText(Path.Combine(dir, $"{stem}.broken-2020-01-0{i}T000000.json"), $"old {i}");

        File.WriteAllText(path, "{ broken by hand");
        Assert.False(mgr.Load().Succeeded);
        mgr.SetVmNic("vm1", null, "Ethernet 2");

        var kept = BrokenCopiesOf(path);
        Assert.Equal(ConfigManager.KeptBrokenCopies, kept.Length);
        Assert.Contains(kept, f => !Path.GetFileName(f).Contains("broken-2020-", StringComparison.Ordinal));
    }
}
