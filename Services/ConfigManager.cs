using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Models;
using Microsoft.Extensions.Logging;
using ZeroZero.Mqtt;

namespace HyperVManagerTray.Services;

/// <summary>
/// What a <see cref="ConfigManager.ConfigReloaded"/> subscriber is told: the freshly-loaded config, and
/// whether the reload actually changed anything the <see cref="NetworkMonitor"/> acts on (issue #49).
///
/// <para>Before this existed, every subscriber got only the config and had to assume the worst. The
/// NetworkMonitor's "worst" is a full NIC enumeration plus a registry Class-key walk that can reach
/// <c>UpdateSwitchBindingAsync</c> — i.e. <b>a cosmetic write could move a real VM's switch</b>. So
/// changing the log level, or saving the Settings window's position, re-evaluated the network. Two
/// separate agents independently built private opt-outs around that (a <c>raiseReloaded: false</c>
/// parameter, and a UI-side re-entrancy guard justified by it); this event arg replaces the need for
/// either by answering the question at the one place that can actually answer it — the config store,
/// which is the only thing that sees both the before and the after.</para>
/// </summary>
public sealed class ConfigReloadedEventArgs(AppConfig config, bool affectsNetwork) : EventArgs
{
    /// <summary>The newly-loaded config — the same object as <see cref="ConfigManager.Current"/>.</summary>
    public AppConfig Config { get; } = config;

    /// <summary>
    /// True when this reload changed at least one field the <see cref="NetworkMonitor"/> consumes, so it
    /// must re-evaluate. <b>Conservatively true</b>: see <see cref="ConfigManager.AffectsNetwork"/> — a
    /// false here is a positive assertion that nothing network-relevant moved, and it is earned by
    /// comparing everything EXCEPT an explicit list of known-cosmetic fields.
    ///
    /// <para>Subscribers other than the NetworkMonitor should ignore this and refresh regardless: it
    /// answers "must the network be re-evaluated?", not "did anything change?".</para>
    /// </summary>
    public bool AffectsNetwork { get; } = affectsNetwork;
}

/// <summary>
/// Loads <c>config.json</c>, exposes the current <see cref="AppConfig"/>, and watches the file
/// for changes (debounced) so edits take effect without a restart.  Rules are kept sorted by
/// ascending priority after every load.
/// </summary>
public sealed class ConfigManager : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented          = true,
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters             = { new JsonStringEnumConverter() }
    };

    private readonly string _configPath;
    // Non-generic ILogger so App can route ConfigManager's save/reload lines to the "ui" category →
    // ui.log (issue #21). The category is chosen by App at construction, not by the type parameter.
    private readonly ILogger _logger;
    // Live log-level gate (issue #22). Kept in sync with the loaded config.LogLevel on every Load so a
    // level change — via UpdateLogLevel (Settings) or a manual config.json edit — applies with no restart.
    private readonly LogLevelSwitch? _levelSwitch;
    private readonly FileSystemWatcher _watcher;
    private readonly System.Threading.Timer _debounceTimer;
    // volatile: written by Load (which runs on the debounce timer thread, on a UI-dispatched Reload, and
    // inside _saveLock) and read by Current from every thread in the app without taking the lock.
    private volatile AppConfig _config = new();
    // Serialises SaveAndReload so overlapping saves (the rules editor commits each control edit via a
    // fire-and-forget Task.Run, so rapid edits can overlap) queue instead of colliding — otherwise a
    // second File.WriteAllText can hit the prior write's FileShare handle (spurious "could not save"),
    // or a stale snapshot can finish last and silently lose an update. A plain lock (not SemaphoreSlim)
    // so a ConfigReloaded subscriber that re-enters on the same thread can't self-deadlock.
    private readonly object _saveLock = new();

    /// <summary>Raised after the config is reloaded (file change or rule addition), carrying WHAT the
    /// reload means — see <see cref="ConfigReloadedEventArgs.AffectsNetwork"/> (issue #49). NOT raised
    /// when a reload FAILED — see <see cref="OnDebounceElapsed"/>: nothing was reloaded, so telling
    /// subscribers otherwise would hand them stale data dressed as fresh (issue #39).</summary>
    public event EventHandler<ConfigReloadedEventArgs>? ConfigReloaded;

    /// <summary>
    /// Raised (at most once per broken save — see <see cref="_failureAnnounced"/>) when an unsolicited
    /// reload could not parse config.json, so the app is still running on the previous settings and the
    /// user's edit did NOT take effect (issue #39). The subscriber is expected to say so out loud.
    /// Startup is deliberately NOT routed through this event — no one is subscribed yet when the
    /// constructor runs; check <see cref="LastLoad"/> instead.
    /// </summary>
    public event EventHandler<ConfigLoadOutcome>? ConfigLoadFailed;

    /// <summary>The most recently loaded configuration. After a FAILED load this still holds the
    /// previous, successfully-loaded config — never a half-parsed or empty one.</summary>
    public AppConfig Current => _config;

    /// <summary>
    /// The outcome of the most recent <see cref="Load"/>. Exists mainly so startup can detect a corrupt
    /// config.json (which the constructor's own Load hits before any <see cref="ConfigLoadFailed"/>
    /// subscriber can exist) and surface it rather than silently starting on an empty default.
    /// </summary>
    public ConfigLoadOutcome LastLoad { get; private set; } = ConfigLoadOutcome.Success(0, 0);

    // True once a failed load has been announced, so a debounce storm (editors save repeatedly) or a
    // long-broken file doesn't balloon on every tick. Cleared by the next successful load — in
    // <see cref="Load"/> itself, NOT here in the debounce path, which is the whole point: SaveAndReload
    // pauses the watcher, writes a valid file and calls Load() directly, so a re-arm that lived only in
    // OnDebounceElapsed would never run for an in-app edit. The latch would then stay stuck true after
    // (broken file → balloon → user changes anything in Settings), and the NEXT breakage would be
    // swallowed in silence — the app running on rules the user never wrote and saying nothing, which is
    // precisely the issue #39 defect this latch exists to fix. Same say-it-once/re-arm discipline App
    // applies to a failed switch apply (_lastNotifiedFailure).
    //
    // volatile: set on the debounce timer thread, cleared by any thread that completes a successful Load.
    private volatile bool _failureAnnounced;

    // True once ANY load has succeeded, so a save can tell "this is the user's config" from "this is the
    // empty default _config was initialised to because the file never parsed". Never cleared: a LATER
    // failed load leaves the last good config live, and writing that back over a broken hand-edit is the
    // intended self-heal (ABrokenConfigIsAnnouncedAgainAfterAnInAppSaveSucceeded depends on it). It is
    // only the never-loaded case that must not reach the file. See SaveAndReload's guard.
    //
    // volatile: set by whichever thread completes the first successful Load, read by every saver.
    private volatile bool _everLoaded;

    public ConfigManager(string configPath, ILogger logger, LogLevelSwitch? levelSwitch = null)
    {
        _configPath  = configPath;
        _logger      = logger;
        _levelSwitch = levelSwitch;
        _debounceTimer = new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

        // FileSystemWatcher throws on a directory that does not exist, and %AppData%\HyperVManagerTray
        // is ours to create — unlike the app directory, which the installer always made.
        var configDir = Path.GetDirectoryName(configPath)!;
        Directory.CreateDirectory(configDir);

        _watcher = new FileSystemWatcher(configDir, Path.GetFileName(configPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true
        };
        _watcher.Changed += (_, _) => _debounceTimer.Change(500, Timeout.Infinite);

        Load();
    }

    /// <summary>
    /// Reads and deserialises config.json, ordering rules by priority, and REPORTS what happened
    /// (issue #39). Errors are still logged rather than thrown — a broken hand-edit must not take the
    /// tray app down — but they are no longer swallowed: the returned <see cref="ConfigLoadOutcome"/>
    /// (also stored on <see cref="LastLoad"/>) lets every caller distinguish "your edit is now live"
    /// from "your edit was rejected and the old settings are still running", which is the whole point.
    /// On failure <see cref="Current"/> is left untouched — the last good config stays live.
    /// </summary>
    public ConfigLoadOutcome Load()
    {
        try
        {
            var json = File.ReadAllText(_configPath);
            var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            loaded.Rules = [.. loaded.Rules.OrderBy(r => r.Priority)];
            // A missing section deserialises to the property initialiser, but an explicit
            // "mqtt": null (or "settings": null inside it) overwrites it with null. Repair both here,
            // so AppConfig.Mqtt is never null downstream and a hand-blanked section reads as
            // "configured, disabled" rather than crashing every consumer of it.
            loaded.Mqtt ??= new MqttSection();
            loaded.Mqtt.Settings ??= new MqttSettings();
            DropHostComputeStops(loaded);
            GiveRulesIds(loaded);
            _config = loaded;
            // The file parsed, so the next failure is news again. This is the ONE place every successful
            // load flows through — the constructor, the debounce tick, SaveAndReload's read-back and the
            // App diagnostics Reload button all land here — which is exactly why the re-arm belongs here and
            // not in any single caller (see _failureAnnounced).
            _failureAnnounced = false;
            // Latched beside the re-arm, and here for the same reason: this is the one place every
            // successful load flows through, so no caller can forget to unlock saving.
            _everLoaded = true;
            // Apply the loaded verbosity to the live gate immediately (issue #22) — this is the single
            // place every path (startup, UpdateLogLevel's SaveAndReload, a manual file edit) flows through.
            if (_levelSwitch is not null) _levelSwitch.MinimumLevel = loaded.LogLevel;
            _logger.LogInformation("Config loaded from {Path} ({RuleCount} rules, {VmCount} VMs)",
                _configPath, _config.Rules.Count, _config.VirtualMachines.Count);
            return LastLoad = ConfigLoadOutcome.Success(_config.Rules.Count, _config.VirtualMachines.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load config from {Path} — keeping the previously loaded config", _configPath);
            return LastLoad = ConfigLoadOutcome.Failure(ex.Message);
        }
    }

    // Set once a load has turned a rule's Host Compute Service stop into "leave alone", so the change is
    // logged once per run rather than on every reload of a file that still says Stop.
    private volatile bool _hostComputeStopDropLogged;

    /// <summary>
    /// Reads a rule's stored Host Compute Service stop as "leave alone": that service is stopped only from
    /// the dashboard. The file keeps saying Stop until the next write, so the change is logged once.
    /// </summary>
    private void DropHostComputeStops(AppConfig loaded)
    {
        var rules = loaded.Rules.Where(r => r.HostComputeService == RuleServiceAction.Stop).ToList();
        if (rules.Count == 0) return;
        foreach (var rule in rules) rule.HostComputeService = null;

        if (_hostComputeStopDropLogged) return;
        _hostComputeStopDropLogged = true;
        _logger.LogWarning("Rule(s) {Rules} asked to stop the Hyper-V Host Compute Service; that service is "
                           + "stopped only from the dashboard, so the setting now reads as leave alone",
                           string.Join(", ", rules.Select(r => $"'{r.Name}'")));
    }

    /// <summary>
    /// Gives every rule without an ID — or with one another rule already carries — a fresh one, flagged so
    /// the identity migration writes it down. A rule is found by its ID alone, so two rules must never
    /// share one; the file is not written here, because a load has no business writing.
    /// </summary>
    internal static void GiveRulesIds(AppConfig loaded)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in loaded.Rules)
        {
            if (!string.IsNullOrWhiteSpace(rule.Id) && seen.Add(rule.Id.Trim())) continue;
            rule.Id = ConfigIdentityMigration.NewRuleId();
            rule.IdGeneratedOnLoad = true;
            seen.Add(rule.Id);
        }
    }

    /// <summary>
    /// Runs the identity migration against the config as it stands inside the save lock, and writes its
    /// result when it changed anything. <paramref name="plan"/> is handed the live config and must not
    /// change it. Returns what the plan decided, or null when the config has never loaded.
    /// </summary>
    public IdentityMigrationResult? ApplyIdentityMigration(Func<AppConfig, IdentityMigrationResult> plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        IdentityMigrationResult? result = null;
        if (!_everLoaded) return null;
        SaveAndReload(
            () =>
            {
                result = plan(_config);
                return result.Changed
                    ? new SaveRequest(With(
                          vms:      result.Config.VirtualMachines,
                          rules:    result.Config.Rules,
                          fallback: result.Config.Fallback),
                          $"Settings migrated to identifiers ({result.Resolved.Count} resolved, "
                          + $"{result.Unresolved.Count} needing attention) and saved to {_configPath}")
                    : null;
            },
            "Failed to save the settings migrated to identifiers");
        return result;
    }

    private void OnDebounceElapsed(object? _)
    {
        _logger.LogInformation("Config file changed — reloading");
        // Snapshot BEFORE Load swaps _config, so the reload can be classified against what it replaced
        // (issue #49). A hand-edit to config.json is classified by exactly the same rule as an in-app
        // write — editing the file's logLevel by hand must no more re-evaluate the network than the
        // Settings combo that writes the same field.
        var before  = _config;
        var outcome = Load();

        if (!outcome.Succeeded)
        {
            // Nothing was reloaded. Raising ConfigReloaded here would hand NetworkMonitor the stale
            // config as if it were the user's new intent (and trigger a switch re-evaluation off it),
            // and would tell an open Settings window to re-render the old values as freshly read —
            // the exact "surface claims a state the app hasn't confirmed" defect #37 fixed elsewhere.
            if (_failureAnnounced) return;   // same broken file, still broken — say it once
            _failureAnnounced = true;
            try { ConfigLoadFailed?.Invoke(this, outcome); }
            catch (Exception ex) { _logger.LogError(ex, "A ConfigLoadFailed subscriber threw an exception"); }
            return;
        }

        // No re-arm here: Load() already cleared _failureAnnounced when it succeeded, for every caller.
        try { ConfigReloaded?.Invoke(this, new ConfigReloadedEventArgs(_config, AffectsNetwork(before, _config))); }
        catch (Exception ex) { _logger.LogError(ex, "A ConfigReloaded subscriber threw an exception"); }
    }

    /// <summary>
    /// Appends a new rule to config.json, saves it, and triggers an immediate reload.
    /// The FileSystemWatcher is paused during the write to avoid a redundant debounced reload.
    /// </summary>
    public void AddBridgedRule(NetworkRule rule) => SaveAndReload(
        () => new SaveRequest(
            With(rules: [.. _config.Rules, rule]),
            $"Rule '{rule.Name}' added and saved to {_configPath}"),
        $"Failed to save new rule '{rule.Name}'");

    /// <summary>
    /// Appends a new <see cref="VmTarget"/> for the host VM <paramref name="vm"/> to config.json and reloads.
    /// Does nothing if that VM ID is already managed.
    /// </summary>
    public void AddVmToConfig(DiscoveredVm vm) => SaveAndReload(
        () =>
        {
            ArgumentNullException.ThrowIfNull(vm);
            if (string.IsNullOrWhiteSpace(vm.Id) || _config.FindVm(vm.Id) is not null)
            {
                _logger.LogInformation("AddVmToConfig: '{Name}' ({Id}) is already in config — skipping.", vm.Name, vm.Id);
                return null;
            }

            var newVm = new VmTarget
            {
                Id      = HostIdentity.Bare(vm.Id),
                Name    = vm.Name,
                NicId   = vm.NicId is null ? null : HostIdentity.Bare(vm.NicId),
                NicName = SettingsOptions.NormalizeNicName(vm.NicName),
            };

            return new SaveRequest(
                With(vms: [.. _config.VirtualMachines, newVm]),
                $"VM '{vm.Name}' ({newVm.Id}) added and saved to {_configPath}");
        },
        $"Failed to save new VM '{vm?.Name}'");

    /// <summary>
    /// Removes a managed VM from config.json and reloads: the one with <paramref name="vmId"/>, or — for an
    /// entry not identified yet, which has no ID — the first unidentified entry labelled
    /// <paramref name="unidentifiedName"/>. Does nothing when there is no such entry.
    /// </summary>
    public void RemoveVmFromConfig(string vmId, string? unidentifiedName = null) => SaveAndReload(
        () =>
        {
            VmTarget? target = string.IsNullOrWhiteSpace(vmId)
                ? _config.VirtualMachines.FirstOrDefault(v =>
                      string.IsNullOrWhiteSpace(v.Id) && string.Equals(v.Name, unidentifiedName, StringComparison.Ordinal))
                : _config.FindVm(vmId);
            if (target is null)
            {
                _logger.LogInformation("RemoveVmFromConfig: '{Id}' not found in config — skipping.", vmId);
                return null;
            }

            return new SaveRequest(
                With(vms: [.. _config.VirtualMachines.Where(v => !ReferenceEquals(v, target))]),
                $"VM '{target.Name}' ({target.Id}) removed and saved to {_configPath}");
        },
        $"Failed to remove VM '{vmId}'");

    /// <summary>
    /// Persists a new <see cref="AppConfig.LogLevel"/> to config.json and reloads (issue #18 —
    /// surfaced in the Settings window; previously config.json-only).  A no-op when the level is
    /// unchanged, so opening Settings and closing it doesn't needlessly rewrite the file.
    /// The reload runs through <see cref="Load"/>, which applies the new level to the live
    /// <see cref="LogLevelSwitch"/> immediately — all logs pick it up with no restart (issue #22).
    /// </summary>
    public void UpdateLogLevel(LogLevel level) => SaveAndReload(
        () =>
        {
            if (_config.LogLevel == level)
            {
                _logger.LogInformation("UpdateLogLevel: already {Level} — skipping.", level);
                return null;
            }

            return new SaveRequest(
                With(logLevel: level),
                $"Log level set to {level} and saved to {_configPath}");
        },
        $"Failed to save log level {level}");

    /// <summary>
    /// Turns "install a new release without asking" on or off. A no-op when the value is already
    /// stored, so opening Settings and closing it rewrites nothing. The reload raises
    /// <see cref="ConfigReloaded"/>, which is where the policy is started or stopped, so the switch
    /// takes effect at once rather than at the next start.
    /// </summary>
    public void UpdateInstallUpdatesAutomatically(bool enabled) => SaveAndReload(
        () =>
        {
            if (_config.InstallUpdatesAutomatically == enabled)
            {
                _logger.LogInformation("UpdateInstallUpdatesAutomatically: already {Enabled} — skipping.", enabled);
                return null;
            }

            return new SaveRequest(
                With(installUpdatesAutomatically: enabled),
                $"Automatic update installing set to {enabled} and saved to {_configPath}");
        },
        $"Failed to save automatic update installing {enabled}");

    /// <summary>
    /// Updates the "when the bridged network is lost" action and delay for the managed VM with
    /// <paramref name="vmId"/> (issue #18).  <paramref name="action"/> is the canonical string (null = do
    /// nothing); <paramref name="delaySeconds"/> is clamped to a sane range. Does nothing if no such VM is
    /// managed, or if the value is already what's stored.
    /// </summary>
    /// <remarks>
    /// The live <see cref="VmTarget"/> is NOT mutated: a fresh copy carrying the new values replaces the
    /// target in a new list which is only swapped in via <see cref="Load"/> after a successful write —
    /// so a failed save (e.g. an OneDrive/AV file lock) can't leave <c>_config</c> diverged from disk
    /// with a possibly-destructive action armed (the NetworkMonitor reads these values live).
    /// </remarks>
    public void SetVmBridgeLostAction(string vmId, string? action, int delaySeconds) => SaveAndReload(
        () =>
        {
            var vm = _config.FindVm(vmId);
            if (vm is null)
            {
                _logger.LogInformation("SetVmBridgeLostAction: '{Id}' not found in config — skipping.", vmId);
                return null;
            }

            // Honour the XML-doc's promise: canonicalise the action and clamp the delay before persisting.
            var normalizedAction = SettingsOptions.NormalizeBridgeLostAction(action);
            var normalizedDelay  = SettingsOptions.NormalizeDelaySeconds(delaySeconds);

            if (vm.OnBridgeLostAction == normalizedAction && vm.OnBridgeLostDelaySeconds == normalizedDelay)
            {
                _logger.LogInformation("SetVmBridgeLostAction: '{Name}' already {Action} ({Delay}s) — skipping.",
                    vm.Name, normalizedAction ?? "none", normalizedDelay);
                return null;
            }

            return new SaveRequest(
                With(vms: ReplaceVm(vm, CopyVm(vm, v =>
                {
                    v.OnBridgeLostAction       = normalizedAction;
                    v.OnBridgeLostDelaySeconds = normalizedDelay;
                }))),
                $"Bridge-lost action for VM '{vm.Name}' set to {normalizedAction ?? "none"} ({normalizedDelay}s) and saved to {_configPath}");
        },
        $"Failed to save bridge-lost action for VM '{vmId}'");

    /// <summary>
    /// Sets which of a managed VM's network adapters the app reconnects — issue #41 — by the adapter's ID.
    /// A null <paramref name="nicId"/> means the VM's only adapter. <paramref name="nicName"/> is the label
    /// shown for it. No-op when the VM is absent or the adapter is already the stored one.
    /// </summary>
    /// <remarks>
    /// Follows the same discipline as <see cref="SetVmBridgeLostAction"/>: the live <see cref="VmTarget"/>
    /// is never mutated — a fresh copy carrying the new adapter (and every other field verbatim, so a
    /// hand-edited bridge-lost action can't be dropped by an adapter edit) replaces the target in a new
    /// list, swapped in only via <see cref="Load"/> after a successful write.
    /// </remarks>
    public void SetVmNic(string vmId, string? nicId, string? nicName) => SaveAndReload(
        () =>
        {
            var vm = _config.FindVm(vmId);
            if (vm is null)
            {
                _logger.LogInformation("SetVmNic: '{Id}' not found in config — skipping.", vmId);
                return null;
            }

            var id    = string.IsNullOrWhiteSpace(nicId) ? null : HostIdentity.Bare(nicId);
            var label = SettingsOptions.NormalizeNicName(nicName);
            if (string.Equals(vm.NicId, id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(vm.NicName, label, StringComparison.Ordinal))
            {
                _logger.LogInformation("SetVmNic: '{Name}' already uses '{Nic}' — skipping.", vm.Name, label);
                return null;
            }

            return new SaveRequest(
                With(vms: ReplaceVm(vm, CopyVm(vm, v =>
                {
                    v.NicId   = id;
                    v.NicName = label;
                }))),
                $"Network adapter for VM '{vm.Name}' set to '{label}' ({id ?? "its only adapter"}) and saved to {_configPath}");
        },
        $"Failed to save the network adapter for VM '{vmId}'");

    /// <summary>Stores the name now shown for the managed VM with <paramref name="vmId"/>. Does nothing when no
    /// such VM is managed.</summary>
    public void SetVmName(string vmId, string name) => SaveAndReload(
        () => _config.FindVm(vmId) is { } vm && vm.Name != name
            ? new SaveRequest(With(vms: ReplaceVm(vm, CopyVm(vm, v => v.Name = name))),
                $"VM '{vm.Name}' ({vmId}) is now called '{name}', saved to {_configPath}")
            : null,
        $"Failed to save the name of VM '{vmId}'");

    /// <summary>A copy of <paramref name="vm"/> with <paramref name="change"/> applied. Every field is
    /// carried, so an edit to one setting cannot drop another.</summary>
    private static VmTarget CopyVm(VmTarget vm, Action<VmTarget> change)
    {
        var copy = new VmTarget
        {
            Id                       = vm.Id,
            Name                     = vm.Name,
            NicId                    = vm.NicId,
            NicName                  = vm.NicName,
            OnBridgeLostAction       = vm.OnBridgeLostAction,
            OnBridgeLostDelaySeconds = vm.OnBridgeLostDelaySeconds,
        };
        change(copy);
        return copy;
    }

    /// <summary>The managed VM list with <paramref name="old"/> swapped for <paramref name="replacement"/>.
    /// Call only inside the save lock.</summary>
    private List<VmTarget> ReplaceVm(VmTarget old, VmTarget replacement) =>
        [.. _config.VirtualMachines.Select(v => ReferenceEquals(v, old) ? replacement : v)];

    /// <summary>
    /// Replaces the entire rules list (issue #23 — the Network editor). Each rule is sanitised through a
    /// fresh copy before it is written (name/switch trimmed, priority clamped, a valid MAC canonicalised,
    /// CIDR/MAC blanks→null, an INVALID MAC/CIDR dropped to null, target-VM list cleaned) so a malformed
    /// hand-edit can't be persisted verbatim. Follows
    /// the same build-fresh-then-swap discipline as the other mutators: the new list is only swapped in via
    /// <see cref="Load"/> after a successful write, and the live <see cref="AppConfig"/> is never mutated.
    /// A no-op when the cleaned list already equals what's stored.
    /// </summary>
    public void SaveRules(IReadOnlyList<NetworkRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var cleaned = rules.Select(CleanRule).ToList();

        SaveAndReload(
            () =>
            {
                if (RulesEqual(cleaned, _config.Rules))
                {
                    _logger.LogInformation("SaveRules: rules unchanged — skipping.");
                    return null;
                }

                return new SaveRequest(
                    With(rules: cleaned),
                    $"Saved {cleaned.Count} network rule(s) to {_configPath}");
            },
            "Failed to save network rules");
    }

    /// <summary>
    /// Updates the fallback switch and its target VMs (issue #23), by identifier. A null
    /// <paramref name="virtualSwitch"/> keeps the current switch; a switch that is set replaces any name an
    /// older document left unidentified. The target list is the managed VMs' IDs. No-op when nothing changed.
    /// </summary>
    public void SetFallback(SwitchRef? virtualSwitch, IEnumerable<string> targetVmIds)
    {
        var targets = CleanIds(targetVmIds);

        SaveAndReload(
            () =>
            {
                // Read inside the lock with the comparison it feeds — otherwise a keep-the-switch save could
                // resolve against a fallback another mutator is concurrently replacing.
                var current = _config.Fallback;
                var next = new FallbackAction
                {
                    SwitchId            = virtualSwitch is null ? current.SwitchId : HostIdentity.Bare(virtualSwitch.Id),
                    SwitchName          = virtualSwitch is null ? current.SwitchName : virtualSwitch.Name,
                    LegacyVirtualSwitch = virtualSwitch is null ? current.LegacyVirtualSwitch : null,
                    TargetVmIds         = targets,
                    LegacyTargetVms     = current.LegacyTargetVms,
                };

                if (Json(next) == Json(current))
                {
                    _logger.LogInformation("SetFallback: unchanged — skipping.");
                    return null;
                }

                return new SaveRequest(
                    With(fallback: next),
                    $"Fallback switch set to '{next.SwitchName}' ({next.SwitchId}) with {targets.Count} target VM(s) and saved to {_configPath}");
            },
            "Failed to save fallback switch");
    }

    /// <summary>
    /// Drops every name an older document left unidentified: the rules' and the fallback's unidentified
    /// switch and VM names, and managed VMs that were never identified. What the settings window's
    /// "forget" does once the person has decided those names refer to nothing on this host.
    /// </summary>
    public void ForgetUnresolvedNames() => SaveAndReload(
        () =>
        {
            if (ConfigIdentityMigration.Outstanding(_config).Count == 0) return null;
            var rules = _config.Rules.Select(r =>
            {
                var copy = CleanRule(r);
                copy.LegacyVirtualSwitch = null;
                copy.LegacyTargetVms     = null;
                return copy;
            }).ToList();
            var fallback = new FallbackAction
            {
                SwitchId    = _config.Fallback.SwitchId,
                SwitchName  = _config.Fallback.SwitchName,
                TargetVmIds = [.. _config.Fallback.TargetVmIds],
            };
            return new SaveRequest(
                With(vms: [.. _config.VirtualMachines.Where(v => !string.IsNullOrWhiteSpace(v.Id))],
                     rules: rules, fallback: fallback),
                $"Unidentified names forgotten and saved to {_configPath}");
        },
        "Failed to forget the unidentified names");

    /// <summary>
    /// Returns a sanitised deep copy of a rule (see <see cref="SaveRules"/>). This is the persistence
    /// boundary that makes the round-trip guarantee true: a MAC or CIDR that is NOT well-formed is
    /// dropped to <c>null</c> ("don't match on it") rather than persisted verbatim, so a malformed
    /// hand-edited value can't survive an unrelated edit-and-save (the UI already blocks committing an
    /// invalid value, but this enforces it even for a value that reached here another way). A valid MAC
    /// is canonicalised; blanks become null. A rule without an ID is given one here, so every rule the
    /// editor writes can be told apart from every other.
    /// </summary>
    internal static NetworkRule CleanRule(NetworkRule r) => new()
    {
        Id                  = string.IsNullOrWhiteSpace(r.Id) ? ConfigIdentityMigration.NewRuleId() : r.Id.Trim(),
        IdGeneratedOnLoad   = r.IdGeneratedOnLoad,
        Name                = r.Name?.Trim() ?? string.Empty,
        Priority            = SettingsOptions.NormalizePriority(r.Priority),
        SwitchId            = HostIdentity.Bare(r.SwitchId),
        SwitchName          = r.SwitchName?.Trim() ?? string.Empty,
        LegacyVirtualSwitch = string.IsNullOrWhiteSpace(r.LegacyVirtualSwitch) ? null : r.LegacyVirtualSwitch.Trim(),
        TargetVmIds         = CleanIds(r.TargetVmIds),
        LegacyTargetVms     = r.LegacyTargetVms is { Count: > 0 } legacy ? SettingsOptions.CleanVmList(legacy) : null,
        AutoStart           = r.AutoStart,
        // "None" is stored as absent, so a rule that never used the setting round-trips unchanged.
        VmManagementService     = r.VmManagementService is RuleServiceAction.None ? null : r.VmManagementService,
        HostComputeService      = r.HostComputeService  is RuleServiceAction.None ? null : r.HostComputeService,
        ServiceStopDelaySeconds = SettingsOptions.NormalizeDelaySeconds(r.ServiceStopDelaySeconds),
        Conditions    = new RuleConditions
        {
            // IsValidMac/IsValidCidr treat null/blank as valid ("don't match"); an invalid, non-blank
            // value fails the guard and is dropped to null rather than written back malformed.
            AdapterMac = SettingsOptions.IsValidMac(r.Conditions?.AdapterMac)
                             ? SettingsOptions.CanonicalizeMac(r.Conditions?.AdapterMac)
                             : null,
            IpCidr     = SettingsOptions.IsValidCidr(r.Conditions?.IpCidr)
                             ? SettingsOptions.BlankToNull(r.Conditions?.IpCidr)
                             : null,
        },
    };

    /// <summary>Identifiers trimmed of braces and blanks, each once, in the order given.</summary>
    private static List<string> CleanIds(IEnumerable<string>? ids) =>
        [.. (ids ?? []).Where(i => !string.IsNullOrWhiteSpace(i))
                       .Select(HostIdentity.Bare)
                       .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>A value as it would reach the file — the shape a change is judged on.</summary>
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, WriteOptions);

    /// <summary>
    /// Structural equality of two rule lists — used to skip a redundant write. Compared as the file would
    /// hold them, so a field added to the rule tomorrow cannot be forgotten here.
    /// </summary>
    private static bool RulesEqual(IReadOnlyList<NetworkRule> a, IReadOnlyList<NetworkRule> b) =>
        Json(a) == Json(b);

    /// <summary>
    /// Inserts or updates the saved-original-name record for a renamed adapter (issue #15), keyed by
    /// <see cref="AdapterNameOverride.DeviceInstanceId"/>, then saves and reloads.  Any existing record
    /// for the same device is replaced (so a re-rename updates <c>CurrentFriendlyName</c> without
    /// losing the true original).
    /// </summary>
    public void UpsertAdapterName(AdapterNameOverride entry) => SaveAndReload(
        () =>
        {
            var others = _config.AdapterNames
                .Where(a => !a.DeviceInstanceId.Equals(entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));

            return new SaveRequest(
                With(adapterNames: [.. others, entry]),
                $"Adapter-name record for '{entry.DeviceInstanceId}' saved to {_configPath}");
        },
        $"Failed to save adapter-name record for '{entry.DeviceInstanceId}'");

    /// <summary>
    /// Persists the Settings window's last on-screen rect (physical px) to config.json (issue #31), so
    /// it reopens where the user left it.  A no-op when the rect is unchanged, so opening and closing
    /// Settings without moving it doesn't rewrite the file.
    /// </summary>
    /// <remarks>
    /// This mutator used to pass <c>raiseReloaded: false</c> to keep the <see cref="NetworkMonitor"/> from
    /// re-evaluating the network — moving a VM's switch — every time the user closed Settings. That
    /// opt-out is gone (issue #49) and nothing replaced it at this call site: the rect properties are
    /// named in <see cref="NonNetworkProperties"/>, so <see cref="ConfigReloadedEventArgs.AffectsNetwork"/>
    /// comes out false for this write on its own and the monitor stands down without being told to. The
    /// point of the change is that this is now a fact about the DATA rather than a promise each mutator
    /// has to remember to make.  Throws on a write failure like the other mutators; the caller (a
    /// <c>Closed</c> handler) is expected to swallow it — a lost rect is cosmetic.
    ///
    /// <para><b>Cosmetic, but not harmless if it races.</b> This runs on the UI thread from
    /// <c>OnClosed</c>, at the exact moment the window's last LostFocus commit may still be in flight on
    /// a thread-pool thread — and <see cref="With"/> rewrites the WHOLE file, so a snapshot taken here
    /// against a stale <c>_config</c> would write that thread's edit back out of existence. The snapshot
    /// (and the unchanged-check, which is equally a read of <c>_config</c>) are therefore built inside
    /// the save lock like every other mutator's; see <see cref="SaveAndReload"/>.</para>
    /// </remarks>
    public void SaveSettingsWindowRect(WindowRect rect) => SaveAndReload(
        () =>
        {
            if (_config.SettingsWindowX      == rect.X     && _config.SettingsWindowY      == rect.Y &&
                _config.SettingsWindowWidth  == rect.Width && _config.SettingsWindowHeight == rect.Height)
            {
                _logger.LogDebug("SaveSettingsWindowRect: unchanged — skipping.");
                return null;
            }

            return new SaveRequest(
                With(settingsWindowRect: rect),
                $"Settings window rect {rect.Width}×{rect.Height} at ({rect.X},{rect.Y}) saved to {_configPath}");
        },
        "Failed to save the Settings window rect");

    /// <summary>
    /// Applies <paramref name="mutate"/> to the <c>mqtt</c> section and saves, writing nothing when the
    /// section comes out unchanged. The whole read-modify-write is the module's
    /// <c>IMqttSettingsStore.Update</c> contract: a caller holding a stale snapshot commits one field
    /// without rolling back what a sibling changed meanwhile.
    ///
    /// <para><b>The snapshot is built inside the save lock, and that is the point of routing it through
    /// a builder.</b> <paramref name="mutate"/> runs against a copy of the config the previous write
    /// just landed, so two quick edits — the panel committing a device name while a successful connect
    /// records its endpoint — cannot each read the same "before" and have the second silently revert the
    /// first. See <see cref="SaveAndReload"/>'s <c>build</c> remarks for the general form and for the
    /// case that produced the rule (issue #31).</para>
    /// </summary>
    public void UpdateMqtt(Action<MqttSection> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        SaveAndReload(
            () =>
            {
                var section = _config.Mqtt.Copy();
                mutate(section);
                // Serialised comparison rather than a field list, for the same reason NetworkProjection
                // serialises: a field a comparison forgets reads as unchanged and is never written.
                if (SectionJson(section) == SectionJson(_config.Mqtt)) return null;

                // Never names a value: the section carries the broker password.
                return new SaveRequest(With(mqtt: section), $"MQTT settings saved to {_configPath}");
            },
            "Failed to save the MQTT settings");
    }

    /// <summary>The section as it would reach the file — the shape a change is judged on.</summary>
    internal static string SectionJson(MqttSection section) =>
        JsonSerializer.Serialize(section, WriteOptions);

    // ── "Does this reload matter to the network?" (issue #49) ──────────────────────────────────────

    /// <summary>
    /// The config.json property names (camelCase, exactly as <see cref="WriteOptions"/> writes them) that
    /// the <see cref="NetworkMonitor"/> demonstrably does NOT read. Determined by reading every
    /// <c>_config.Current</c> access the monitor makes, transitively:
    /// <list type="bullet">
    /// <item><c>AdapterMatcher.Evaluate(_config.Current)</c> → <c>Rules</c> + <c>Fallback</c>.</item>
    /// <item><c>ApplyAsync</c> → <c>VirtualMachines</c> (a target's <c>NicName</c> is what
    ///   <c>ApplySwitchAsync</c> binds) and <c>Rules</c> (a matched rule's <c>AutoStart</c>/<c>TargetVms</c>
    ///   start VMs).</item>
    /// <item><c>ScheduleDisconnectActions</c> → <c>VirtualMachines</c> (<c>OnBridgeLostAction</c> and its
    ///   delay can PAUSE/SAVE/SHUT DOWN a VM).</item>
    /// </list>
    /// Everything else — the verbosity gate, the saved adapter-rename originals, the Settings window's
    /// rect — is never read on any path the monitor can reach.
    ///
    /// <para><b>This list is the exclusion, not the inclusion, and that direction is the entire safety
    /// argument.</b> <see cref="NetworkProjection"/> compares the serialised config with exactly these
    /// names removed, so every OTHER property — including one added to <see cref="AppConfig"/> tomorrow by
    /// someone who never reads this comment — lands in the comparison automatically and triggers a
    /// re-evaluation. Getting a skip wrong strands a VM with no network, silently; getting a
    /// re-evaluation wrong costs a NIC enumeration. So a skip must be EARNED by naming a field here after
    /// checking the monitor doesn't read it; the default, for anything unclassified, is to re-evaluate.</para>
    /// </summary>
    internal static readonly string[] NonNetworkProperties =
    [
        "logLevel",            // the live verbosity gate (issue #22) — applied by Load, read by the loggers
        "adapterNames",        // saved original adapter descriptions (issue #15) — read by the rename dialog
        "settingsWindowX",     // the Settings window's rect (issue #31) — read by WindowPlacement only
        "settingsWindowY",
        "settingsWindowWidth",
        "settingsWindowHeight",
        "mqtt",                // broker settings and endpoint memory (issue #75) — read by MqttService only
        // Whether a release installs itself. Read by AppUpdate alone; the monitor neither reads it nor
        // acts on it, so toggling it must not re-evaluate the network and move a machine's switch.
        "installUpdatesAutomatically",
    ];

    /// <summary>
    /// Whether the move from <paramref name="before"/> to <paramref name="after"/> touched anything the
    /// <see cref="NetworkMonitor"/> acts on — i.e. whether this reload is allowed to move a VM's switch.
    /// See <see cref="NonNetworkProperties"/> for how the answer is derived and why it defaults to true.
    /// </summary>
    internal static bool AffectsNetwork(AppConfig before, AppConfig after) =>
        !string.Equals(NetworkProjection(before), NetworkProjection(after), StringComparison.Ordinal);

    /// <summary>
    /// The config as JSON with the <see cref="NonNetworkProperties"/> stripped out — a structural
    /// fingerprint of "everything the network cares about".
    ///
    /// <para>Deliberately built by serialising and REMOVING, rather than by hand-copying the three
    /// interesting fields into a new object. A hand-built projection is the same trap as
    /// <see cref="With"/>: a field it forgets to name reads as "unchanged" on both sides and compares
    /// equal — which here would mean silently never re-evaluating for it. Serialising means a property
    /// only escapes the comparison by being named above, on purpose.</para>
    ///
    /// <para>Reuses <see cref="WriteOptions"/> so the fingerprint is over exactly the shape that reaches
    /// the file, and <see cref="Load"/> sorts rules by priority on both sides, so two configs that differ
    /// only in the order rules were written compare equal — correctly: the monitor evaluates them sorted.
    /// Runs at most once per config write over a file of a few KB; the pass it may save enumerates every
    /// NIC on the host.</para>
    /// </summary>
    private static string NetworkProjection(AppConfig config)
    {
        var node = JsonSerializer.SerializeToNode(config, WriteOptions)!.AsObject();
        foreach (var name in NonNetworkProperties) node.Remove(name);
        // A VM is found by its ID. Its name is only shown, and a rename must not end a manual override.
        foreach (var vm in node["virtualMachines"]?.AsArray() ?? []) vm?.AsObject().Remove("name");
        return node.ToJsonString();
    }

    /// <summary>What a mutator decided to write: the whole-config snapshot, and the line to log once it
    /// lands. Returned by the builder <see cref="SaveAndReload"/> runs INSIDE the save lock.</summary>
    private readonly record struct SaveRequest(AppConfig Config, string SuccessMessage);

    /// <summary>
    /// Runs <paramref name="build"/> and, if it asked for a write, serialises its snapshot to config.json,
    /// reloads, and raises <see cref="ConfigReloaded"/> — with the watcher paused so the write itself
    /// doesn't trigger a second, debounced reload.  On failure the error is logged and rethrown so the
    /// caller can surface it.  Shared by every config-mutating method.
    ///
    /// <para>Every successful write raises the event; what it does NOT do is make each mutator guess who
    /// cares (issue #49). The event carries <see cref="ConfigReloadedEventArgs.AffectsNetwork"/>, computed
    /// here from the before/after configs, so a mutator cannot forget to opt out of a network
    /// re-evaluation it had no business triggering — there is nothing left to remember. This replaced a
    /// <c>raiseReloaded: false</c> parameter that <see cref="SaveSettingsWindowRect"/> had to pass by
    /// hand, whose real cost was the next cosmetic mutator that didn't.</para>
    /// </summary>
    /// <param name="build">
    /// Builds the snapshot to write, or returns <c>null</c> to write nothing (the mutator found its value
    /// already stored, or its target VM absent).
    ///
    /// <para><b>This runs INSIDE <see cref="_saveLock"/>, and that is load-bearing — not a detail.</b> A
    /// mutator's snapshot is built from <c>_config</c> via <see cref="With"/>, i.e. it is a read of the
    /// live config; every unnamed field falls through to the value <c>_config</c> holds AT BUILD TIME.
    /// Building it before taking the lock therefore made every mutator a read-modify-write race with
    /// every other one, and <see cref="With"/> writes the WHOLE file, so the loser did not merely lose
    /// its own field — it wrote its stale copy of every OTHER field back over the winner's.
    ///
    /// The reported case (a code review of the #31 batch): the user retypes a VM's NIC name in the
    /// Settings combo and then closes the window. LostFocus fires <c>SetVmNicName</c> on a thread-pool
    /// thread, which builds its snapshot; <c>OnClosed</c> fires <see cref="SaveSettingsWindowRect"/> on
    /// the UI thread, which reads the OLD VirtualMachines list; the NIC write takes the lock and lands;
    /// the rect write then takes the lock and puts the old VM list back. The edit is gone from disk, with
    /// no error and nothing said — a cosmetic write silently eating a functional one. Building inside the
    /// lock makes each mutator read the config the previous one just wrote.</para>
    ///
    /// <para>The same applies to a mutator's no-op/absent guards, which are also reads of <c>_config</c>:
    /// they belong inside the builder, so "is this VM present?" and "is this value already stored?" are
    /// answered against the same config the snapshot is built from.</para>
    /// </param>
    /// <param name="failureMessage">Message logged if the write throws.</param>
    private void SaveAndReload(Func<SaveRequest?> build, string failureMessage)
    {
        // Serialise the whole build+write+reload so concurrent saves queue rather than clobbering each
        // other. The build is inside deliberately — see the <paramref name="build"/> remarks.
        lock (_saveLock)
        {
            // Never write a config that was never read. _config is initialised to an EMPTY AppConfig and
            // is only replaced by a successful Load, so if the file exists but has never parsed, every
            // mutator's With(...) snapshot is that empty default — and the write below is whole-document.
            // One ordinary save (closing Settings suffices) would then put a blank config over the user's
            // real file. Refuse instead, and throw rather than no-op silently: every mutator already
            // throws on a write failure so the caller can say so, and a save that quietly did nothing is
            // the "surface reports a state the app never confirmed" defect ConfigLoadUi exists to prevent.
            if (!_everLoaded)
            {
                _logger.LogError("{Message} — config.json has never been read successfully, so there is no "
                                 + "loaded config to write. Refusing to overwrite {Path}.",
                                 failureMessage, _configPath);
                throw new InvalidOperationException(
                    "config.json has not been loaded successfully, so nothing can be saved over it. "
                    + "Fix the file and reload.");
            }

            if (build() is not { } request) return;   // nothing to write

            // The config this write replaces. Captured inside the lock, before the write, for the same
            // reason the builder runs inside it: it is a read of _config, and it must pair with the
            // snapshot that is about to be written, not with one a concurrent mutator has since replaced.
            var before = _config;

            _watcher.EnableRaisingEvents = false;
            try
            {
                // The file about to be replaced does not parse, so it holds something nobody can get back
                // — a hand-edit with a typo in it. Keep a copy before the self-heal writes over it.
                PreserveUnreadableFile();

                WriteAtomic(_configPath, JsonSerializer.Serialize(request.Config, WriteOptions));
                _logger.LogInformation("{Message}", request.SuccessMessage);

                // We just serialised this object ourselves, so a failed read-back is a bug (or the file
                // was clobbered between the write and the read) — either way _config still holds the
                // PREVIOUS config, so announcing a reload would publish stale state as new (issue #39).
                if (!Load().Succeeded)
                {
                    _logger.LogError("Config was written to {Path} but could not be re-read — subscribers "
                                     + "were NOT notified and the previously loaded config is still live.",
                                     _configPath);
                    return;
                }

                ConfigReloaded?.Invoke(this, new ConfigReloadedEventArgs(_config, AffectsNetwork(before, _config)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Message}", failureMessage);
                throw;
            }
            finally
            {
                _watcher.EnableRaisingEvents = true;
            }
        }
    }

    /// <summary>How many <c>.broken-</c> copies are kept beside config.json before the oldest are dropped.</summary>
    internal const int KeptBrokenCopies = 5;

    /// <summary>
    /// Serialises to a temporary file beside <paramref name="path"/> and renames it over the target, so the
    /// file a reader sees is always either the whole old config or the whole new one — never the truncated
    /// middle of a write. <c>File.WriteAllText</c> opens the target with <c>FileMode.Create</c>, i.e. it
    /// TRUNCATES the user's config first and only then starts writing it back; losing power, or being
    /// killed, in that window leaves a config.json that no longer parses.
    ///
    /// <para>The temp file is a sibling on purpose: a rename is only atomic within one volume, and
    /// <c>%TEMP%</c> is routinely on another. Flushed through to disk before the rename, so the rename
    /// cannot win the race against the contents it is publishing.</para>
    /// </summary>
    /// <remarks>
    /// The temp name never matches the <see cref="FileSystemWatcher"/> filter, which is the literal config
    /// file name, so writing it cannot provoke a reload of its own.
    /// </remarks>
    private static void WriteAtomic(string path, string contents)
    {
        var tempPath = path + ".tmp";

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(contents);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        try
        {
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // The rename is the only step that can touch the target, so a failure here leaves the previous
            // config whole — which is the point. Clear the temp so the next write starts clean; if even
            // that fails, the original exception is still the one worth reporting.
            try { File.Delete(tempPath); } catch { /* best-effort */ }
            throw;
        }
    }

    /// <summary>
    /// Copies config.json aside under a dated name when it is about to be overwritten while unreadable.
    /// Does nothing when the last load succeeded — an ordinary save replaces a file whose contents are
    /// already loaded and therefore not lost.
    ///
    /// <para>The case this exists for: the app is running on a good config, the user hand-edits the file
    /// and gets the JSON wrong, and then does anything at all in the app. The write is a self-heal — the
    /// last good config goes back on disk — but it also destroys the edit the user was in the middle of,
    /// which may be an hour of rules they cannot retype. Keeping a copy costs a few KB.</para>
    ///
    /// <para>Best-effort by design: a failure to preserve is logged and swallowed. Refusing to save the
    /// user's actual change because a courtesy copy failed would be the worse outcome of the two.</para>
    /// </summary>
    private void PreserveUnreadableFile()
    {
        if (LastLoad.Succeeded) return;

        try
        {
            if (!File.Exists(_configPath)) return;

            var dir      = Path.GetDirectoryName(_configPath)!;
            var stem     = Path.GetFileNameWithoutExtension(_configPath);
            var ext      = Path.GetExtension(_configPath);
            // ISO 8601 basic time form: a colon is not a legal filename character on Windows. Invariant
            // because this is a machine-readable name, and local time because it is read next to the log.
            var stamp    = DateTime.Now.ToString("yyyy-MM-dd'T'HHmmss", CultureInfo.InvariantCulture);
            var pattern  = $"{stem}.broken-*{ext}";
            var kept     = Path.Combine(dir, $"{stem}.broken-{stamp}{ext}");

            File.Copy(_configPath, kept, overwrite: true);
            _logger.LogWarning("config.json at {Path} could not be read and is about to be replaced — "
                               + "kept a copy of it at {Kept}", _configPath, kept);

            // Sorted by NAME, not by timestamp: the stamp format sorts lexicographically in chronological
            // order, and a filename cannot be perturbed by a copy or a sync client the way a file time can.
            var stale = Directory.GetFiles(dir, pattern)
                                 .OrderByDescending(f => f, StringComparer.Ordinal)
                                 .Skip(KeptBrokenCopies);
            foreach (var old in stale)
                try { File.Delete(old); } catch { /* best-effort */ }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not keep a copy of the unreadable config at {Path} — saving anyway",
                             _configPath);
        }
    }

    /// <summary>
    /// Builds a copy of <see cref="Current"/> with only the named fields replaced (each defaults to the
    /// current value). The config mutators funnel through this instead of hand-writing a 5-field
    /// <see cref="AppConfig"/> initialiser each — a hand-written copy that silently drops a field (a
    /// real drift risk as fields are added) can't happen when every unspecified field falls through to
    /// the live value.
    ///
    /// <para><b>Call only from inside <see cref="_saveLock"/></b> — i.e. only from a
    /// <see cref="SaveAndReload"/> builder. "Every unspecified field falls through to the live value" is
    /// precisely what makes this a read of <c>_config</c>, and therefore what makes calling it outside
    /// the lock a lost update of every field the caller did not name. See the remarks on
    /// <see cref="SaveAndReload"/>'s <c>build</c> parameter.</para>
    /// </summary>
    private AppConfig With(
        List<VmTarget>? vms = null,
        List<NetworkRule>? rules = null,
        FallbackAction? fallback = null,
        List<AdapterNameOverride>? adapterNames = null,
        LogLevel? logLevel = null,
        MqttSection? mqtt = null,
        WindowRect? settingsWindowRect = null,
        bool? installUpdatesAutomatically = null) => new()
        {
            VirtualMachines = vms          ?? _config.VirtualMachines,
            Rules           = rules        ?? _config.Rules,
            Fallback        = fallback     ?? _config.Fallback,
            AdapterNames    = adapterNames ?? _config.AdapterNames,
            LogLevel        = logLevel     ?? _config.LogLevel,

            // Carried like every other field, for the reason the remarks above give: this builds the
            // object written over config.json wholesale, so an omitted field is written back as false
            // rather than left alone — which would switch automatic installing off on every unrelated
            // save.
            InstallUpdatesAutomatically = installUpdatesAutomatically ?? _config.InstallUpdatesAutomatically,
            // Carried like every other field: this method builds the object serialised over config.json
            // wholesale, so omitting the section would blank it on every unrelated write (issue #75).
            Mqtt            = mqtt         ?? _config.Mqtt,

            // The Settings window rect (issue #31) MUST be carried through here like every other field:
            // this method builds the object that is serialised over config.json wholesale, so a field it
            // omits is not "left alone" — it is written back as null and permanently lost. Without these
            // four lines, changing the log level (or any rule) would silently erase the saved rect.
            SettingsWindowX      = settingsWindowRect?.X      ?? _config.SettingsWindowX,
            SettingsWindowY      = settingsWindowRect?.Y      ?? _config.SettingsWindowY,
            SettingsWindowWidth  = settingsWindowRect?.Width  ?? _config.SettingsWindowWidth,
            SettingsWindowHeight = settingsWindowRect?.Height ?? _config.SettingsWindowHeight,
        };

    /// <summary>Returns the expected config.json path: in <see cref="AppInfo.DataDir"/>.</summary>
    public static string GetConfigPath() =>
        Path.Combine(AppInfo.DataDir, "config.json");

    /// <summary>
    /// Writes <see cref="DefaultConfig.Json"/> to <paramref name="configPath"/> if no file is there, and
    /// returns whether it created one (issue #38). Startup previously answered a missing config with an
    /// error box and an immediate exit — in an app that ships a full rules editor and tray onboarding
    /// flows, i.e. it refused to start into the very UI that would have fixed the problem. It can
    /// trivially heal itself instead, so it does.
    ///
    /// <para>Called BEFORE the <see cref="ConfigManager"/> (and hence its FileSystemWatcher) exists, so
    /// this write can't trigger a reload, and no <see cref="ConfigReloaded"/> can fire off it — a
    /// startup-path write must never kick <see cref="NetworkMonitor"/> into moving a VM's switch.</para>
    ///
    /// <para>Never throws: if the directory is read-only, the app still starts and the subsequent
    /// <see cref="Load"/> reports the missing file through <see cref="LastLoad"/>, which startup
    /// balloons. A cosmetic self-heal is not worth a fatal.</para>
    /// </summary>
    /// <returns>True if a default config was created; false if one already existed or creation failed.</returns>
    public static bool CreateDefaultIfMissing(string configPath, ILogger? logger = null)
    {
        try
        {
            if (File.Exists(configPath)) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            // Atomic like every other write to this file: an interrupted default write would leave a
            // truncated config.json that never parses, which then blocks saving entirely (see the
            // _everLoaded guard in SaveAndReload).
            WriteAtomic(configPath, DefaultConfig.Json);
            logger?.LogInformation("No config.json at {Path} — created a default one", configPath);
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not create a default config at {Path}", configPath);
            return false;
        }
    }

    /// <summary>
    /// Reads just the <see cref="AppConfig.LogLevel"/> from config.json, for use at startup before
    /// the logger (and hence a full <see cref="ConfigManager"/>) exists.  Falls back to
    /// <see cref="LogLevel.Debug"/> if the file is missing or unreadable.
    /// </summary>
    public static LogLevel ReadLogLevel(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return LogLevel.Debug;
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(configPath), JsonOptions);
            return cfg?.LogLevel ?? LogLevel.Debug;
        }
        catch { return LogLevel.Debug; }
    }

    public void Dispose()
    {
        _debounceTimer.Dispose();
        _watcher.Dispose();
    }
}
