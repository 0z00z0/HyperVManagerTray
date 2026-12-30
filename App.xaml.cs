using System.Diagnostics;
using H.NotifyIcon;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Services;
using HyperVManagerTray.UI;
using ZeroZero.Diagnostics;
using ZeroZero.Lifecycle;
using ZeroZero.Primitives;
using ZeroZero.Tray.WinUI;

namespace HyperVManagerTray;

/// <summary>
/// Application entry point.  Owns the long-lived services (config / Hyper-V / network monitor),
/// the tray icon, and the dashboard popup.  Replaces the old WinForms <c>Program</c> +
/// <c>TrayApplication</c>.  A hidden host window keeps the WinUI app alive while only the tray
/// icon is visible.
/// </summary>
public partial class App : Application
{
    private ILoggerFactory? _loggerFactory;
    private LogLevelSwitch? _logLevelSwitch;   // live minimum level for all file logs (issue #22)
    private ConfigManager?  _config;
    private HyperVManager?  _hyperV;   // switch binding / host-vNIC repair (native WMI, issue #17)
    private VmService?      _vm;       // VM status/metrics/power/IPs via WMI
    private HyperVServiceMonitor? _services;   // vmms / Host Compute Service state, start and stop (issue #114)
    private HyperVServiceControl? _serviceControl;   // the one start/stop path for dashboard, rules and MQTT
    private NetworkMonitor? _monitor;
    private MqttService?    _mqtt;     // broker session and discovery document (issue #75)
    private StartupManager  _startup = null!;
    private AppUpdate?      _update;    // the silent start-up check and the explicit download-and-run one

    private DispatcherQueue  _ui = null!;
    private CrashHandlers?   _crash;
    private TaskbarIcon?     _trayIcon;
    private DashboardWindow? _dashboard;
    private TrayMenu?        _menu;

    // Which of the four single-instance outcomes this launch got. Taken before any logger exists, so
    // it is carried to the first line the log can actually receive.
    private SingleInstanceOutcome _lockOutcome;

    private string _exeDir = AppContext.BaseDirectory;
    // The icon state currently posted. Null = not yet initialised, so the first apply always updates.
    // Holds the rendered STATE (not "is it bridged?") because a failed apply is now its own state that
    // no boolean could express (issue #37).
    private TrayIconState? _iconState;
    private System.Drawing.Icon? _iconImage;
    // The network state's glyph is kept apart from the ring, so a state change mid-operation keeps both.
    private TrayIconState _glyphState;
    private (TrayIconState, ProgressRing?, bool Running)? _paintedIcon;
    private readonly TrayProgress _progress = new();
    private DispatcherQueueTimer? _ringTimer;
    private int _ringFrame;

    // Latches the issue #54 startup milestone for the icon leaving grey, so it is logged once per process
    // and not on every later state change. UI-thread only (set inside OnSwitchApplied's TryEnqueue body).
    private bool _iconMeaningfulLogged;

    // Last tooltip text actually posted, so event-driven rebuilds only touch the UI on a real change
    // (VmService raises StatusesChanged on every refresh, incl. the dashboard's 2.5 s metrics loop).
    private string? _lastTooltip;
    private readonly object _tooltipLock = new();

    public App()
    {
        InitializeComponent();

        // A tray app's lifetime is anchored to the tray icon (a Win32 construct), NOT to any XAML
        // window. With the default OnLastWindowClose policy, a GPU/compositor reset that destroys
        // all our windows from below tears the whole process down as a clean exit (the "vanished
        // tray, zero trace" crash — see Helpers/AppLifecycle.cs). OnExplicitShutdown keeps the
        // process alive through that; the dashboard recreates itself lazily on the next tray click
        // (see ToggleDashboard). AppLifecycle covers the case where the process dies anyway; it is
        // armed in OnLaunched, after the lock, not here.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Issue #54, item 3, measured HERE and emitted later. #54 specifies logging this at OnLaunched's
        // first line, which cannot be done as written: UiActivityLog.Logger is a NullLogger until it is
        // assigned further down (after the config read builds the LoggerFactory), so the call would emit
        // nothing at all. Splitting the measurement from the emission keeps the boundary the issue asked
        // for — a clock read is all that is possible this early anyway — and the line is written the
        // moment there is somewhere to write it. Cheap and ungated: one DateTime read, once per process.
        var onLaunchedAt = DateTime.Now;

        // The UI arm FIRST, before anything that can throw: a WinUI tray app that throws on the
        // dispatcher thread otherwise dies silently (stowed exception in CoreMessagingXP.dll) with
        // nothing in the log.
        RegisterGlobalExceptionHandlers();

        // Single-instance next — before any window or tray icon, and before the relaunch hook is
        // armed. A self-heal relaunch can spawn the new instance while the old one is still
        // milliseconds from terminating, and a resume-from-standby can double-launch via the logon
        // task; two tray processes would both bind virtual switches and race. Held for the process
        // lifetime; the OS releases it on termination (clean exit, crash, or kill).
        _lockOutcome = AppLifecycle.AcquireLock();
        if (!_lockOutcome.IsTaken())
        {
            // The crash log is the only reachable sink this early — the LoggerFactory is not built
            // until after the config read below — and without this a refused launch left no trace
            // anywhere on the machine. Which of the two refusals it was is part of the line: a name
            // this process may not open is not another copy of the app.
            AppInfo.AppendCrashLogLine("LIFECYCLE", SingleInstanceLog.Message(_lockOutcome));
            Exit();   // nothing is armed on this path, so this exit relaunches nothing
            return;
        }

        // Only now that this process is established as the instance: the relaunch hook. Arming it
        // ahead of the lock would turn the refusal above into an unmarked clean exit, which starts a
        // third instance, which is refused in turn, until the relaunch limiter stops it.
        AppLifecycle.Arm();

        // After the arm, so a start that fails from here on ends in a relaunch.
        RegisterCrashHandlers();

        // Opt native Win32 elements (tray context menu, etc.) into system dark mode.
        // Must run before any UI is created so the menu HWND inherits the setting.
        NativeMethods.EnableDarkModeForNativeUi();

        // When resurrected after a GPU-reset teardown, the display subsystem may still be
        // recovering — wait a beat before creating windows/the tray icon so the fresh instance
        // doesn't die to the same reset it was born from.
        if (AppLifecycle.IsRelaunch)
            await Task.Delay(TimeSpan.FromSeconds(5));

        _ui = DispatcherQueue.GetForCurrentThread();

        try
        {
            var configPath = ConfigManager.GetConfigPath();

            var logDir = AppInfo.DataDir;
            Directory.CreateDirectory(logDir);

            // Runs BEFORE the log-level read below, so an upgrade's first start already reads the
            // user's own logLevel. Reported once there is a logger to report to.
            Exception? configMigrationError = null;
            var configMigration = ConfigMigration.Run(
                configPath, ConfigMigration.LegacyPath, ex => configMigrationError = ex);

            // Single live verbosity gate (issue #22): initialised from config.json's logLevel, then
            // consulted per write by the file logger so a Settings/config change applies with no
            // restart. Read directly here — the switch must exist before the full ConfigManager
            // (which updates it on every reload) is built.
            _logLevelSwitch = new LogLevelSwitch(ConfigManager.ReadLogLevel(configPath));

            _loggerFactory = LoggerFactory.Create(b =>
            {
                // Pin the factory minimum to Trace so it never pre-filters ahead of the live switch;
                // _logLevelSwitch is the sole runtime gate for all three logs (issue #22).
                b.SetMinimumLevel(LogLevel.Trace);
                // Category-routing sink: "vm-power" → vm-power.log (issue #20), "ui" → ui.log
                // (issue #21), "mqtt" → mqtt.log (issue #75); everything else → switcher.log. All
                // gated by the live switch.
                b.AddSimpleFileLogger(AppInfo.LogFile, new Dictionary<string, string>
                {
                    ["vm-power"]              = AppInfo.VmPowerLog,
                    ["ui"]                    = AppInfo.UiLog,
                    [MqttService.LogCategory] = AppInfo.MqttLog,
                }, _logLevelSwitch);
            });

            // First write of every run (issue #93): which build produced this log. Warning, and not
            // Information, so it survives a logLevel raised to Warning or Error; a routine startup
            // banner is not Critical, so a logLevel of Critical does drop it. Unconditional, so it
            // lands even when the update check (the only other version-bearing line) never
            // completes, and before anything below can fail.
            _loggerFactory.CreateLogger("startup").LogWarning("{Event}", AppInfo.StartupVersionLine);

            // Which acquisition happened, said at the first point there is a log to say it in — the
            // lock is taken long before this. Warning for the abandoned case: it means the previous
            // instance died without releasing, which is the teardown the relaunch exists for.
            _loggerFactory.CreateLogger("startup").Log(
                _lockOutcome == SingleInstanceOutcome.TakenAbandoned ? LogLevel.Warning : LogLevel.Information,
                "{Event}", SingleInstanceLog.Message(_lockOutcome));

            // Issue #90: which parent started this process and how long passed before OnLaunched, so a
            // slow logon start can be told apart from a slow start of the application's own code.
            _loggerFactory.CreateLogger("startup").LogInformation("{Event}", StartupOrigin.Line(onLaunchedAt));

            // Capture a minidump if the app dies from a NATIVE fault (GDI+, comctl32, the
            // WinUI/Mica compositor during a dock/display/power transition, …).  Those bypass
            // the managed handlers below, so without this a crash leaves no trace at all.
            CrashDumps.TryRegisterLocalDumps(Path.Combine(logDir, "dumps"));

            _startup       = new StartupManager(_loggerFactory.CreateLogger<StartupManager>());
            // Self-heal: a logon task registered by an older build or the installer carries Task
            // Scheduler's defaults — battery restrictions (issue #61), a three-day execution limit —
            // or an older install path. Off the startup path — connecting to the scheduler costs tens
            // of ms, and nothing here waits on the result.
            _ = Task.Run(_startup.TryRepair);
            // The running build is stated rather than left to the update component, which would
            // otherwise read the entry assembly — this app today, but whatever host is running the
            // code tomorrow. The comparison is this app's own decision.
            // The exit is queued rather than run inline: the update flow calling it is still on the
            // stack, and OnExit disposes that flow. Should the queue refuse it, the installer ends the
            // app itself.
            _update = new AppUpdate(
                System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0),
                _loggerFactory.CreateLogger<AppUpdate>(),
                () => _ui.TryEnqueue(OnExit),
                // Read whenever an install is asked about, long after the monitor exists. Absent one,
                // nothing is pending and nothing is held.
                () => _monitor?.BridgeLostActionPending == true);
            // Directories a download left behind on an earlier run — an installer that never started,
            // a run that ended mid-download. Off the startup path; nothing waits on the count.
            _ = Task.Run(() => _update.SweepStaleDownloads());

            // Shared "vm-power" category logger → vm-power.log (issue #20): the begin+outcome audit
            // trail for every VM power action, from both the user (VmService) and automatic triggers
            // (NetworkMonitor autostart / on-bridge-lost).
            var powerLog = _loggerFactory.CreateLogger("vm-power");

            // Shared "ui" category logger → ui.log (issue #21): tray/window/rename UI events plus
            // ConfigManager's settings-change lines. Set the static UI gateway before any UI exists.
            var uiLog = _loggerFactory.CreateLogger("ui");
            UI.UiActivityLog.Logger = uiLog;

            // The first thing written to ui.log, now that there is a logger: the OnLaunched moment
            // captured at the top of this method. Its elapsed is the runtime + WinUI framework share of
            // startup — everything before our first executable line — which #52 could only infer.
            LogStartupMilestone("OnLaunched entered", onLaunchedAt);

            _exeDir  = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

            LogConfigMigration(uiLog, configMigration, configMigrationError, configPath);

            // A missing config.json is no longer fatal (issue #38): write the blank-slate default and
            // carry on into the app, whose Settings editor and tray flows are how the first VM and rule
            // get added anyway. Done here — before the ConfigManager and its watcher exist — so the
            // write can't raise ConfigReloaded and kick off a switch re-evaluation. Balloon'd (not
            // error-boxed) once the tray icon is up, so the user knows a file appeared.
            // Skipped after a FAILED copy: the blank slate would take the retry away.
            bool createdDefaultConfig = ConfigMigration.MayCreateDefault(configMigration)
                                        && ConfigManager.CreateDefaultIfMissing(configPath, uiLog);

            // Shared "mqtt" category logger → mqtt.log (issue #75).
            var mqttLog = _loggerFactory.CreateLogger(MqttService.LogCategory);

            // Discard the flat mqtt block an earlier build wrote, before anything can save over it and
            // destroy it silently. Here — after the copy above has landed the file, and before the
            // ConfigManager and its watcher exist — so the rewrite races nothing.
            MqttLegacyRemoval.Run(configPath, mqttLog);

            _config  = new ConfigManager(configPath, uiLog, _logLevelSwitch);
            _hyperV  = new HyperVManager(_loggerFactory.CreateLogger<HyperVManager>());
            _vm      = new VmService(_loggerFactory.CreateLogger<VmService>(), powerLog);

            // Issue #114: vmms' state gates every VM read. Subscribed before the first poll so the
            // first state read reaches VmService; the poll itself runs on the thread pool. Built before
            // the network monitor, whose rules start and stop the services through the same control.
            _services = new HyperVServiceMonitor(powerLog);
            _services.StateChanged += OnServiceStateChanged;
            _services.Start();
            _serviceControl = new HyperVServiceControl(_vm, _services, powerLog);

            AdapterMatcher.ConnectedCards =
                new NetAdapterState(_loggerFactory.CreateLogger<NetAdapterState>()).ReadConnectedCards;

            _monitor = new NetworkMonitor(_config, _hyperV, _vm, _serviceControl,
                                          _loggerFactory.CreateLogger<NetworkMonitor>(), powerLog);

            await InitTrayIconAsync();

            // No window before the tray icon exists: a window's setup can throw while there is no taskbar.
            _ = new MainWindow();   // never shown; keeps a XAML window around (OnExplicitShutdown owns the real keep-alive)

            // Config feedback needs the tray icon, so it lands here rather than at the load itself.
            AnnounceConfigState(createdDefaultConfig, configMigration);

            // The outcome of an update the previous version started for itself. Needs the tray icon
            // for its balloon, so it lands here with the config feedback.
            ReportTheOutcomeOfAnUnattendedUpdate();

            // A later hand-edit that doesn't parse is announced once per broken save (issue #39) — the
            // app keeps running on the previous settings, and staying quiet about that is how a user
            // ends up debugging dock behaviour against rules that were never loaded.
            _config.ConfigLoadFailed += (_, outcome) =>
                ShowBalloon($"{AppInfo.Name} — config", ConfigLoadUi.BalloonMessage(outcome)!,
                            isError: true, suppressWhenDashboardVisible: false);

            _monitor.SwitchApplied += OnSwitchApplied;

            // Overlap the cold WMI connect with the first evaluation instead of queueing it behind
            // (issue #56 part 2). Start() below arms a 0 ms timer, so the ~2 s of NIC enumeration begins
            // on a timer thread almost immediately and the apply pass only reaches WMI once it finishes —
            // and the connect depends on nothing that enumeration produces. Must be kicked off BEFORE
            // Start() to overlap it at all; fire-and-forget, because nothing here waits on the result and
            // every WMI entry point still connects for itself if this has not landed (or failed).
            _ = _hyperV.PrewarmAsync();

            // The first evaluation waits for the identity migration: an older settings document names
            // its switches and VMs, and a pass over names nothing can be found by would bind nothing.
            // Later reloads that bring a rule without an ID (a hand edit) have it written down too.
            _config.ConfigReloaded += (_, e) =>
            {
                if (e.Config.Rules.Any(r => r.IdGeneratedOnLoad)) _ = Task.Run(RunIdentityMigration);
                // Switching automatic installing takes effect at once rather than at the next start. The
                // call is idempotent, so the unrelated reloads that also land here change nothing.
                _update?.SetAutomaticInstalling(e.Config.InstallUpdatesAutomatically);
                // The running indication counts managed machines only, so the managed set changes it.
                PostTooltipFromCaches();
                _ui.TryEnqueue(() =>
                {
                    try { RefreshTrayIcon(); }
                    catch (Exception ex) { LogCrash("Tray icon refresh", ex); }
                });
            };

            // The stored state, applied now that the config exists. Off is the state an absent setting
            // means, and in it no check is scheduled at all.
            _update.SetAutomaticInstalling(_config.Current.InstallUpdatesAutomatically);
            _ = StartAfterIdentityMigrationAsync();

            // Drive the tray tooltip off VmService's push channel (issue #16, conversion #2):
            //   • OnVmStatuses rebuilds the tooltip from VmService's caches whenever a refresh raises
            //     StatusesChanged, so it reacts to real changes instead of a fixed poll.
            //   • SubscribeStateWatcher keeps a lightweight, always-on state-change watcher running
            //     (NO 2.5 s metrics loop — that stays dashboard-gated), so a VM state change pushes
            //     the tooltip even while the dashboard is closed, without a permanent metrics poll.
            _vm.StatusesChanged += OnVmStatuses;
            // Surface a failed power action as a tray balloon when the dashboard isn't up to show it
            // inline (issue #30, finding 2) — a tray-initiated Start/Shutdown/… that fails is otherwise
            // completely silent.
            _vm.OperationProgress += OnVmOperationFailed;
            _vm.OperationProgress += OnVmOperationRing;
            _vm.SubscribeStateWatcher();

            // Publishing to a broker (issue #75). Inert until the config's mqtt section is enabled and
            // names a host, so a fresh install pays nothing for it beyond the construction here.
            StartMqtt(mqttLog);

            // Show something immediately (caches may still be warming — PreWarmVmCacheAsync fills them).
            PostTooltipFromCaches();

            // Safety net for the ONE tooltip input the state watcher can't push: a guest DHCP IP that
            // appears/changes with no VM state transition (Msvm_ComputerSystem raises no event for it).
            // A slow periodic refresh catches that drift; state changes no longer depend on it. Kept at
            // 60 s to preserve the previous worst-case IP-appearance latency — see TooltipRefreshLoopAsync.
            _ = TooltipRefreshLoopAsync();

            // Pre-warm the VM discovery cache so the right-click menu never blocks the UI
            // thread on first open.  Runs on the thread-pool; rebuilds the menu on the UI
            // thread once data arrives.  Failures are silently swallowed.
            _ = PreWarmVmCacheAsync();

            // Background startup update check — inserts a badge at the top of the tray menu
            // if a newer GitHub release exists.  Never blocks startup; failures are silent.
            _ = CheckForUpdatesOnStartupAsync();

            // Once initial binding has settled, clean up any orphaned management vNICs left on
            // the rule switches by older builds.  Idle-guarded, so it never disturbs a live link.
            _ = HealSwitchOrphansOnStartupAsync();

            // Pre-create and prime the dashboard so its first real open has no white flash:
            // the Mica window's initial (white) composition frame happens now, off-screen.
            CreateDashboard(prime: true);

            _crash!.MarkStartupComplete();
        }
        catch (Exception ex)
        {
            // Logs to crash.log and ends the process unmarked, so the relaunch tries again within its
            // limit. No message box: it would hold the single-instance lock until somebody clicked it.
            _crash!.Report("Startup failed", ex);
        }
    }

    /// <summary>
    /// Tells the user, once, what happened to config.json at startup — the two cases that used to be
    /// silent or fatal:
    /// <list type="bullet">
    ///   <item><b>Created</b> (issue #38): there was no config, so the app wrote a blank-slate one.
    ///         A balloon, not an error box: nothing is wrong, a file simply appeared.</item>
    ///   <item><b>Corrupt</b> (issue #39): a file exists but doesn't parse. The app would otherwise
    ///         start silently on an empty in-memory default — every rule the user wrote quietly absent,
    ///         with no signal beyond a log line. Say so.</item>
    ///   <item><b>Not carried across</b>: an upgrade's config exists but could not be copied to the new
    ///         location. Reported FIRST and instead of the other two — "a default was created" would
    ///         misstate it as a fresh install.</item>
    /// </list>
    /// Not suppressed by a visible dashboard: none of these is shown anywhere else.
    /// </summary>
    private void AnnounceConfigState(bool createdDefault, ConfigMigrationOutcome migration)
    {
        if (ConfigMigration.FailureBalloon(migration, ConfigMigration.LegacyPath) is { } notCopied)
        {
            ShowBalloon($"{AppInfo.Name} — config", notCopied,
                        isError: true, suppressWhenDashboardVisible: false);
            return;
        }

        if (createdDefault)
        {
            ShowBalloon(AppInfo.Name,
                        $"No config.json was found, so a default one was created in {AppInfo.DataDir}. "
                        + "Add your VMs and network rules from Settings.",
                        isError: false, suppressWhenDashboardVisible: false);
            return;
        }

        if (ConfigLoadUi.BalloonMessage(_config!.LastLoad) is { } problem)
            ShowBalloon($"{AppInfo.Name} — config", problem,
                        isError: true, suppressWhenDashboardVisible: false);
    }

    /// <summary>
    /// States the outcome of an update the previous version started for itself. That version could
    /// not: Setup installs unattended over the files it held, so it was gone before an outcome existed.
    /// The running version against the one the update was for is the evidence. Never throws.
    ///
    /// <para>The record is taken and cleared on every start, whatever is done with it, so an attempt is
    /// never reported twice. The log line is written on every path. The balloon is what
    /// <see cref="UpdateStatusUi.UnattendedOutcomeReport"/> decides: an automatic install that worked
    /// says nothing, and a failure is said whichever path started it.</para>
    /// </summary>
    private void ReportTheOutcomeOfAnUnattendedUpdate()
    {
        try
        {
            var log = new UpdateLog(_loggerFactory!.CreateLogger<AppUpdate>());
            if (UnattendedUpdate.Take(AppInfo.DataDir, AppInfo.Version, log) is not { } outcome) return;

            log.Info($"Unattended update to v{outcome.TargetVersion}: {outcome.Verdict}, running v{outcome.RunningVersion}"
                     + (outcome.Automatic ? ", installed automatically" : ", asked for")
                     + (outcome.Refusal is { } refusal ? $" ({refusal})" : "") + ".");
            if (UpdateStatusUi.UnattendedOutcomeReport(outcome) is not { } report) return;

            ShowBalloon($"{AppInfo.Name} — update", report.Message,
                        isError: report.IsError, suppressWhenDashboardVisible: false);
        }
        catch (Exception ex)
        {
            // A report is not worth a failed start-up.
            _loggerFactory?.CreateLogger<AppUpdate>().LogError(ex, "Could not report the unattended update's outcome");
        }
    }

    /// <summary>Writes the outcome of the startup config relocation, which runs before the logger
    /// exists. A failure is an error: the app starts with no config at all.</summary>
    private static void LogConfigMigration(
        ILogger logger, ConfigMigrationOutcome outcome, Exception? error, string configPath)
    {
        switch (outcome)
        {
            case ConfigMigrationOutcome.Copied:
                logger.LogInformation("Copied config.json from {Legacy} to {Path}; the original was left in place",
                                      ConfigMigration.LegacyPath, configPath);
                break;
            case ConfigMigrationOutcome.Failed:
                logger.LogError(error, "Could not copy config.json from {Legacy} to {Path}",
                                ConfigMigration.LegacyPath, configPath);
                break;
        }
    }

    // ── Global crash logging ────────────────────────────────────────────────────

    /// <summary>The UI/XAML-thread arm: ends a failed start, and after startup keeps the tray alive.</summary>
    private void RegisterGlobalExceptionHandlers()
    {
        UnhandledException += (_, e) =>
        {
            if (_crash is { } crash) crash.Report("UI/XAML UnhandledException", e.Exception);
            else LogCrash("UI/XAML UnhandledException", e.Exception);
            e.Handled = true;
        };
    }

    /// <summary>The background-thread and unobserved-task arms, and the dialog for a fatal fault.</summary>
    private void RegisterCrashHandlers()
    {
        _crash = CrashHandlers.Register(new CrashHandlerOptions
        {
            Sink = new CrashSink(this),
            // The app's own state only: marking the exit deliberate would stop the relaunch.
            OnStartupFailure = RemoveTrayIcon,
        });

        // After the handlers, so the crash line is written before the dialog waits for a click.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            // An exception carrying no message used to leave this dialog saying "Unknown error", which
            // reads as a fault in the report rather than in what it is reporting.
            var said = string.IsNullOrWhiteSpace(ex?.Message)
                ? "Nothing more was reported about the fault itself."
                : ex!.Message.Trim();
            NativeMethods.Error(
                $"{AppInfo.Name} has to close after an unexpected fault.\n\n" +
                $"{said}\n\n" +
                $"The full report is written to crash.log in %AppData%\\{AppInfo.Id}.",
                AppInfo.Name);
        };
    }

    /// <summary>Appends a full exception dump to crash.log (and the normal log if available). Never throws.</summary>
    private void LogCrash(string source, Exception? ex)
    {
        try { _loggerFactory?.CreateLogger("Crash").LogError(ex, "Unhandled exception ({Source})", source); }
        catch { /* logging must never throw */ }
        AppInfo.AppendCrashLogLine("CRASH", $"{source}: {ex}{Environment.NewLine}");
    }

    private sealed class CrashSink(App app) : ILogSink
    {
        public void Info(string message) => AppInfo.AppendCrashLogLine("CRASH", message);
        public void Error(string source, Exception? ex) => app.LogCrash(source, ex);
    }

    // A refused or orphaned icon would otherwise stay in the notification area until hovered.
    private void RemoveTrayIcon()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    // ── Tray icon ───────────────────────────────────────────────────────────────

    private async Task InitTrayIconAsync()
    {
        _trayIcon = (TaskbarIcon)Resources["TrayIcon"];
        // At this line the first evaluation has not even been scheduled (_monitor.Start() is a few lines
        // below), so "the app is starting up" is true by construction — the one thing the app can honestly
        // say before it has asked the host anything. It renders GREY: the icon's only question is whether
        // we claim anything about the network, and we do not (issue #58 — #56's amber read as a degraded
        // network on a real taskbar). The reason we have nothing to claim reaches the user through the
        // tooltip, which BuildTooltipText derives from the same status.
        //
        // Asked through IconFor rather than naming a colour here: the mapping from "what the app knows"
        // to "what the pixel says" is that method's job alone, and a literal here would be a second,
        // unguarded copy of it — exactly the call-site decision #56's tooltip bug was made of.
        SetTrayIcon(NetworkStatusUi.IconFor(NetworkStatusUi.SwitchApplyStatus.Starting, bridgedTarget: false));

        // The tray's manual network actions report through the same balloon channel a failed apply uses
        // (issue #37). Not suppressed by a visible dashboard: unlike an automatic apply, these are direct
        // answers to something the user just clicked, and must never be swallowed.
        //
        // The MQTT session is handed over as an ACCESSOR, not a value: StartMqtt runs later in
        // OnLaunched than this (the tray must appear before the broker session is composed), so a
        // reference captured here would be null forever. Settings resolves it when the window is opened,
        // by which time it is set.
        _menu = new TrayMenu(_config!, _monitor!, _hyperV!, _vm!, _startup, _update!, OnExit,
                             (title, message, isError) =>
                                 ShowBalloon(title, message, isError, suppressWhenDashboardVisible: false),
                             () => _mqtt, _serviceControl!);
        _trayIcon.ContextFlyout     = _menu.Flyout;
        _trayIcon.LeftClickCommand  = new RelayCommand(ToggleDashboard);
        _trayIcon.RightClickCommand = new RelayCommand(OnTrayRightClick);

        // Explicit false: the default arms EcoQoS and IDLE_PRIORITY_CLASS across the whole process and
        // never undoes them, which starves the message pump — and so the tray — under host load.
        LogStartupMilestone("tray start-up began (waiting for the taskbar)");
        var started = await TrayStartup.StartAsync(
            () => _trayIcon!.ForceCreate(enablesEfficiencyMode: false), RemoveTrayIcon);
        if (!started.IsCreated)
        {
            AppInfo.AppendCrashLogLine("TRAY",
                $"Tray icon not created: {started.Outcome}, {started.Attempts} attempts in {started.Elapsed.TotalSeconds:0.0} s.");
            _crash!.Report("tray", started.LastError);   // ends the process
        }

        // Issue #54 milestone. ForceCreate() has returned, so Shell_NotifyIcon(NIM_ADD) was accepted —
        // "created", deliberately not "visible": when the shell paints it (or whether it folds it into
        // the overflow chevron) is not something this process is told.
        LogStartupMilestone($"tray icon created (shell accepted the add; {started.Outcome}, {started.Attempts} attempts, "
                          + $"{LatencyLog.FormatMs(started.Elapsed.TotalMilliseconds)} waiting for the taskbar and attempting)");
    }

    // ── Interactive-path instrumentation (issue #54) ────────────────────────────

    /// <summary>Entry timestamp of the previous right-click, for the idle gap on the next one. See below.</summary>
    private long _lastRightClickTicks;

    /// <summary>
    /// The tray right-click handler. Its ONLY behaviour is <c>_menu.RefreshState()</c>, exactly as before
    /// issue #54 — everything else here is measurement, and this method must stay that way. #54 exists
    /// because #52's page-in hypothesis is unfalsifiable without numbers; a change that altered the timing
    /// while adding the timers would make the first measurement worthless.
    ///
    /// <para><b>What this can and cannot see.</b> H.NotifyIcon's default <c>ContextMenuMode</c> is
    /// <c>PopupMenu</c> (verified against the 2.4.1 package: "This value is the default value"), so the
    /// order is shell message → <c>RightClickCommand</c> (us) → H.NotifyIcon converts the
    /// <c>MenuFlyout</c> to a native Win32 menu and calls <c>TrackPopupMenuEx</c>. We are handed control
    /// once, before the menu exists, and are never called back once it does. So <b>menu-open latency
    /// cannot be measured from in here at all</b>, and this method does not pretend to: it reports the
    /// rebuild, which is ours, and refuses to call it the menu's.</para>
    ///
    /// <para><b>How it makes #52 falsifiable anyway</b>, without measuring the thing directly: by
    /// correlation across consecutive lines. Working set at entry says how much of the process was
    /// resident when the click landed; the idle gap says how long Windows had to trim it. #52 predicts a
    /// first-click-after-idle line at a low working set followed, seconds later, by one several times
    /// higher — the pages faulted back in by the very open that felt slow. If instead both lines sit at
    /// the same working set after a long idle, the page-in theory is dead and the cause is elsewhere.
    /// Either way the log answers it, which today's cannot.</para>
    ///
    /// <para><b>Cost when logging is off: nothing measurable.</b> The disabled path is the original one
    /// line plus a timestamp read (<c>Stopwatch.GetTimestamp</c> — a counter read, no syscall). The
    /// working-set read is a real Win32 call and is gated behind <c>IsEnabled</c>; so is composing the
    /// line, since the string is the expensive part and the level switch may be about to discard it.</para>
    /// </summary>
    private void OnTrayRightClick()
    {
        // Unconditional, and cheap enough to be: it makes the gap honest. Were this tracked only on the
        // enabled path, the reported gap after a spell at a quieter log level would be the time since the
        // last LOGGED right-click — silently over-reporting idle, which is the one covariate #52 turns on.
        var now      = Stopwatch.GetTimestamp();
        var previous = _lastRightClickTicks;
        _lastRightClickTicks = now;

        if (!UiActivityLog.Logger.IsEnabled(LogLevel.Debug))
        {
            _menu!.RefreshState();
            return;
        }

        // Read before doing any work of our own — twice over. It is the honest boundary (the question is
        // what the click ARRIVED to, not what our own rebuild grew it to), and it keeps this Win32 call
        // outside the timed region below, so the one figure this method reports cannot be inflated by the
        // act of measuring it.
        var workingSet = Environment.WorkingSet;

        var sw = Stopwatch.StartNew();
        _menu!.RefreshState();
        sw.Stop();

        var sincePrevious = previous == 0
            ? (TimeSpan?)null
            : Stopwatch.GetElapsedTime(previous, now);

        UiActivityLog.Logger.LogDebug("{Event}",
            LatencyLog.RightClickLine(sw.Elapsed.TotalMilliseconds, workingSet, sincePrevious));
    }

    /// <summary>
    /// Emits a startup milestone as elapsed since the OS process start (issue #54, item 3).
    ///
    /// <para><see cref="Process.StartTime"/> rather than a timestamp taken in <c>Main</c>, deliberately:
    /// #52's finding is that ~2 s of the ~2 s to a visible icon is runtime + WinUI framework startup that
    /// runs before any line of ours could execute. A baseline captured in our own code would exclude
    /// exactly the share that dominates the number, and would report a flattering ~0 ms.</para>
    ///
    /// <para>Information, not Debug: startup happens once, so these cost nothing per-interaction, and #52
    /// needed them on an ordinary boot rather than one staged with the verbosity turned up. The
    /// <c>Process</c> read is behind the level check regardless. Never throws — a milestone is diagnostic,
    /// and <see cref="Process.StartTime"/> can throw if the process is exiting underneath us.</para>
    /// </summary>
    private static void LogStartupMilestone(string milestone, DateTime? measuredAt = null)
    {
        if (!UiActivityLog.Logger.IsEnabled(LogLevel.Information)) return;

        try
        {
            using var self   = Process.GetCurrentProcess();
            var elapsed      = (measuredAt ?? DateTime.Now) - self.StartTime;
            UiActivityLog.Logger.LogInformation("{Event}", LatencyLog.StartupLine(
                milestone, elapsed.TotalMilliseconds, AppLifecycle.IsRelaunch));
        }
        catch { /* instrumentation must never affect the thing it measures, least of all fatally */ }
    }

    // ── Switch-applied → update icon + open dashboard ───────────────────────────

    private void OnSwitchApplied(object? sender, MatchResult result)
    {
        _ui.TryEnqueue(() =>
        {
            try
            {
                ApplyTrayIcon(result);
                _dashboard?.OnSwitchApplied(result);
            }
            catch (Exception ex) { LogCrash("OnSwitchApplied UI update", ex); }
        });

        // A failed apply is otherwise only a log line (issue #37) — balloon it, exactly as a failed VM
        // power action does. Auto-switching is the app's core job; when it silently fails the user
        // debugs "the VM has no network" from scratch while every surface says everything is fine.
        NotifyIfApplyFailed(result);

        // The app just (re)bound a virtual switch — the one switch-change the state watcher can't see —
        // so invalidate VmService's switch cache, show the new switch name at once, and kick a refresh
        // for fresh VM IPs (which lands back on the tooltip via OnVmStatuses → StatusesChanged).
        //
        // The uplink verdict deliberately is NOT read here: it comes from the switch map this line has
        // just invalidated, so anything read now describes the host BEFORE the rebind. The refresh below
        // ends in OnVmStatuses, which re-asks and re-renders every tray surface with a current answer.
        _vm?.InvalidateSwitchCache();
        PostTooltipFromCaches();
        _ = _vm?.RefreshOnceAsync();
    }

    /// <summary>
    /// Sets the tray icon from an applied result and the switch's current uplink verdict. UI thread only.
    ///
    /// <para>Called from two places, and it needs both: <see cref="OnSwitchApplied"/> for a change the
    /// RULES made, and <see cref="OnVmStatuses"/> for a change the HOST made underneath a decision the
    /// rules already settled. Unplugging a dock from a switch every rule still agrees on produces no
    /// apply pass at all, so an icon driven only by the first would stay green over a VM with no
    /// network — the #37 defect, arrived at from the other direction.</para>
    /// </summary>
    private void ApplyTrayIcon(MatchResult result)
    {
        // The rules' INTENT (a non-fallback switch was picked) only decides WHICH success colour
        // to use once the apply is confirmed — NetworkStatusUi.IconFor gates it on the outcome.
        // Deriving the icon straight from the switch, as this did before issue #37, is
        // what let a failed bind show a confident green "bridged". Compared by switch ID.
        bool bridgedTarget = !HostIdentity.Same(result.SwitchId, _config!.Current.Fallback.SwitchId);
        var  state         = NetworkStatusUi.IconFor(result.ApplyStatus, bridgedTarget, UplinkOf(result));
        if (state == _iconState) return;

        _iconState = state;
        SetTrayIcon(state);

        // Issue #54, item 3 — the milestone that matters to the user, logged where the fact
        // actually becomes true rather than inferred by subtracting switcher.log timestamps
        // across files (which is what #52 had to do to arrive at "~8 s", and at second
        // resolution). The first ESTABLISHED state is the moment the icon first means
        // something — success or failure alike. #52's real complaint is the length of the
        // window before that; this is the number for it.
        //
        // NetworkStatusUi.IsEstablished, not an inline `state != Unknown` (issue #56): the
        // icon now starts amber rather than grey, so the old test would have called Starting
        // "established" and logged this milestone at ~2 s — turning #56's part 1 into a
        // spurious 6 s improvement on the very metric its part 2 is measured by.
        if (!_iconMeaningfulLogged && NetworkStatusUi.IsEstablished(state))
        {
            _iconMeaningfulLogged = true;
            LogStartupMilestone($"tray icon first showed an established state ({state})");
        }
    }

    /// <summary>
    /// What the switch named by <paramref name="result"/> has for a way out — the fallback's NAT switch
    /// answers <see cref="SwitchUplinkState.NotExternal"/>, since it has no uplink to lose and marking it
    /// short of one would put an amber icon over a perfectly healthy NAT host. Compared by switch ID.
    /// </summary>
    private SwitchUplinkState UplinkOf(MatchResult result)
    {
        if (_vm is null || _config is null) return SwitchUplinkState.Unknown;
        return HostIdentity.Same(result.SwitchId, _config.Current.Fallback.SwitchId)
            ? SwitchUplinkState.NotExternal
            : _vm.UplinkOf(result.SwitchId);
    }

    // Keeps the no-uplink balloon to one per onset: the same latch-what-was-shown rule the apply-failure
    // balloon uses, and its own instance so a recovered uplink re-arms this message and nothing else.
    private readonly FailureAnnouncer _uplinkWarning = new();

    /// <summary>
    /// Balloons a bridged switch that has no way out. Distinct from <see cref="NotifyIfApplyFailed"/>
    /// because the apply did not fail — the bind worked, the VM's adapter is where the rules asked for
    /// it, and the host is what is missing — so it can never be reached through
    /// <c>NetworkStatusUi.FailureMessage</c>. Silent for every other verdict, which re-arms the latch,
    /// so a dock that goes and comes back announces itself once each time it goes and never in between.
    ///
    /// <para><b>Not suppressed for a user-initiated pass</b>, unlike the failure balloon. That rule
    /// exists so one click does not produce two reports of the same fact, and this is a different fact:
    /// an override onto the bridged switch reports that the VM moved, which is true and complete about
    /// the move and says nothing whatsoever about there being no network on the other side. Suppressing
    /// this would leave the one warning that matters unsaid at the one moment it is most wanted.</para>
    /// </summary>
    private void NotifyIfUplinkLost(MatchResult result)
    {
        try
        {
            bool bridgedTarget = !HostIdentity.Same(result.SwitchId, _config!.Current.Fallback.SwitchId);
            var  text = NetworkStatusUi.BridgeHasNoUplink(result.ApplyStatus, bridgedTarget, UplinkOf(result))
                ? NetworkStatusUi.UplinkLostMessage(
                    string.IsNullOrWhiteSpace(result.SwitchName) ? result.SwitchId : result.SwitchName)
                : null;

            var message = _uplinkWarning.Next(text, userInitiated: false);
            if (message is null) return;

            // The dashboard says the same thing inline, on the host card and on every affected VM card.
            ShowBalloon($"{AppInfo.Name} — network", message,
                        isError: true, suppressWhenDashboardVisible: true,
                        onShown: () => _uplinkWarning.MarkAnnounced(message));
        }
        catch (Exception ex) { LogCrash("Uplink-lost tray toast", ex); }
    }

    /// <summary>
    /// <summary>
    /// <see cref="VmService.StatusesChanged"/> handler — the tooltip's event source. Fires on a
    /// background thread after a refresh has already updated VmService's caches, so it just rebuilds
    /// the tooltip from those caches (no WMI) and posts it. Together with the always-on
    /// <see cref="VmService.SubscribeStateWatcher"/> this makes the tooltip track VM state changes
    /// even while the dashboard is closed (issue #16, conversion #2).
    /// </summary>
    private void OnVmStatuses(IReadOnlyList<Models.VmStatus> statuses)
    {
        PostTooltipFromCaches();

        _ui.TryEnqueue(() =>
        {
            _progress.Settle(statuses);
            try { RefreshTrayIcon(); }
            catch (Exception ex) { LogCrash("Tray progress ring", ex); }
        });

        // This read is where a changed uplink verdict arrives, and no apply pass need have run for it to
        // have changed: a dock unplugged under a switch the rules still agree on moves the host without
        // moving the rules. The icon and the balloon are therefore refreshed from the LAST applied
        // result, not from a new one. Nothing published here claims anything the app has not read —
        // NetworkStatusUi gates the amber state on a CONFIRMED apply and a CONFIRMED down uplink.
        if (_monitor?.LastApplied is not { } applied) return;

        _ui.TryEnqueue(() =>
        {
            try { ApplyTrayIcon(applied); }
            catch (Exception ex) { LogCrash("Tray icon refresh", ex); }
        });
        NotifyIfUplinkLost(applied);
    }

    /// <summary>
    /// <see cref="HyperVServiceMonitor.StateChanged"/> (background thread). vmms leaving or reaching the
    /// running state switches VmService's reads off or on; Unknown is a failed read, not a change, so it
    /// leaves VmService as it was. The tooltip names any service that is down.
    /// </summary>
    private void OnServiceStateChanged(Models.HyperVServiceKind kind, Models.HyperVServiceState state)
    {
        if (kind == Models.HyperVServiceKind.VirtualMachineManagement && state != Models.HyperVServiceState.Unknown)
            _vm?.SetServiceAvailable(state == Models.HyperVServiceState.Running);
        // A host that could not be read at start-up can be now: names left waiting get their identifiers.
        if (kind == Models.HyperVServiceKind.VirtualMachineManagement && state == Models.HyperVServiceState.Running)
            _ = Task.Run(() =>
            {
                RunIdentityMigration();
                // The switches return with vmms, whoever started it; the last pass may have failed without them.
                _monitor?.RequestPass();
            });
        PostTooltipFromCaches();
    }

    // ── Identity migration ──────────────────────────────────────────────────────

    // One migration pass at a time. Waited on rather than skipped: start-up and vmms reaching running
    // arrive together, and the first evaluation must not begin while the other trigger's pass is writing.
    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    // The unresolved names already reported, so each is logged once per run however often it is seen.
    private readonly HashSet<string> _reportedUnresolved = new(StringComparer.Ordinal);
    private bool _unresolvedAnnounced;

    /// <summary>Runs the identity migration once, then starts the network monitor whatever it found. A
    /// host that cannot be read within the bound starts the monitor on the names as they are.</summary>
    private async Task StartAfterIdentityMigrationAsync()
    {
        try { await Task.Run(RunIdentityMigration).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false); }
        catch (Exception ex) { _loggerFactory?.CreateLogger("App").LogWarning(ex, "Identity migration did not finish before the first evaluation"); }
        _monitor?.Start();
    }

    /// <summary>
    /// Turns the names an older settings document holds into identifiers, against the live host, and has
    /// ConfigManager write the result. A name matching exactly one object is migrated; one matching none
    /// or several stays as it is and is reported once in the log and, the first time, in a balloon —
    /// Settings lists it for as long as it remains. Never throws.
    /// </summary>
    private void RunIdentityMigration()
    {
        if (_config is null) return;
        var log = _loggerFactory?.CreateLogger("App");
        _migrationGate.Wait();
        try
        {
            if (!ConfigIdentityMigration.HasWork(_config.Current)) return;

            var host   = HostInventory.ReadHyperV();
            var result = _config.ApplyIdentityMigration(current => ConfigIdentityMigration.Plan(current, host));
            if (result is null) return;

            foreach (var line in result.Resolved) log?.LogInformation("Identity migration: {Line}", line);

            // Only a judged name is news: with the host unreadable nothing was decided yet.
            var judged = result.Unresolved.Where(u => u.Matches is not null).ToList();
            List<UnresolvedName> fresh;
            lock (_reportedUnresolved) fresh = [.. judged.Where(u => _reportedUnresolved.Add(u.Key))];
            foreach (var item in fresh) log?.LogWarning("Identity migration: {Item}", item.Describe());
            if (!host.Readable)
                log?.LogInformation("Identity migration: Hyper-V could not be read — names are kept until it can be");

            if (fresh.Count > 0 && !_unresolvedAnnounced)
            {
                _unresolvedAnnounced = true;
                ShowBalloon($"{AppInfo.Name} — settings",
                            "Some settings name a VM, virtual switch or network adapter that could not be "
                            + "identified on this host. Settings lists them; nothing acts on them until they are fixed.",
                            isError: true, suppressWhenDashboardVisible: false);
            }
        }
        catch (Exception ex) { log?.LogWarning(ex, "Identity migration failed"); }
        finally { _migrationGate.Release(); }
    }

    /// <summary>
    /// Shows a tray balloon for a failed VM power action. A failed start names the VM and Hyper-V's
    /// reason and is shown even while the dashboard is open (issue #69) — see
    /// <see cref="VmPowerUi.SuppressWhenDashboardVisible"/>; any other failed action is left to the
    /// dashboard card while the dashboard is visible.
    ///
    /// <para>This originally existed for the tray VM-Power submenu, whose failures were invisible (issue
    /// #30, finding 2). That menu is gone (issue #34), but this balloon is now MORE load-bearing, not
    /// less: the remaining producer is <see cref="Models.VmOpOrigin.Auto"/> — a rule's auto-start, or an
    /// on-bridge-lost pause/save/shutdown — which fires with no user watching and possibly no window
    /// open. Without this, a failed automatic power action would be log-only.</para>
    ///
    /// <para>Fired on a background thread by <see cref="VmService.OperationProgress"/>; marshalled to
    /// the UI. Never throws.</para>
    /// </summary>
    private void OnVmOperationFailed(Models.VmOperationProgress p)
    {
        if (p.Phase != Models.VmOpPhase.Failed) return;
        // Every failed action, not only a start, names what did not happen and why: the card's short
        // line is not enough on its own, and a balloon that said only "Power action failed" left a
        // person with neither the operation nor the reason.
        var message = VmPowerUi.FailedMessage(p.VmName, p.Kind, p.Detail ?? p.Message);
        ShowBalloon($"{AppInfo.Name} — {p.VmName}", message,
                    isError: true,
                    suppressWhenDashboardVisible: VmPowerUi.SuppressWhenDashboardVisible(p.Kind));
    }

    // Decides whether a failed apply is announced, and remembers what actually WAS announced so a
    // persisting failure isn't re-toasted on every NetworkChange (SwitchApplied fires on every blip,
    // including the "no change needed" fast path). It also keeps this automatic balloon quiet for passes
    // a user command already reports. See Helpers/FailureAnnouncer for both rules and why they exist.
    private readonly FailureAnnouncer _applyFailure = new();

    /// <summary>
    /// Balloons a failed switch-apply (issue #37), mirroring <see cref="OnVmOperationFailed"/>: the
    /// dashboard shows the failure inline on the HOST NETWORK card, so the toast is suppressed while
    /// it's visible. Called on <see cref="NetworkMonitor"/>'s background thread; never throws.
    /// </summary>
    private void NotifyIfApplyFailed(MatchResult result)
    {
        try
        {
            var message = _applyFailure.Next(NetworkStatusUi.FailureMessage(result), result.UserInitiated);
            if (message is null) return;

            // Latch inside onShown, not here: ShowBalloon may suppress the toast when the dashboard is
            // visible, and a message marked announced but never shown would never be shown again.
            ShowBalloon($"{AppInfo.Name} — network", message,
                        isError: true, suppressWhenDashboardVisible: true,
                        onShown: () => _applyFailure.MarkAnnounced(message));
        }
        catch (Exception ex) { LogCrash("Failed-apply tray toast", ex); }
    }

    /// <summary>
    /// Posts a tray balloon from any thread. <paramref name="suppressWhenDashboardVisible"/> skips it
    /// when the dashboard is up and already showing the same information inline. Never throws — a
    /// notification failure must not take the app down.
    ///
    /// <para><paramref name="onShown"/> runs on the UI thread only if the notification was genuinely
    /// posted — i.e. not suppressed and not thrown out. Callers that dedupe repeat announcements must
    /// record the message HERE rather than before the call: whether the balloon is shown is decided
    /// inside this lambda (it needs the dashboard's visibility on the UI thread), so a caller that
    /// latches up front records toasts that were never shown.</para>
    /// </summary>
    private void ShowBalloon(string title, string message, bool isError, bool suppressWhenDashboardVisible,
                             Action? onShown = null)
    {
        // Issue #54, item 2. Measured from HERE — before the hop — because the delay under suspicion is
        // the hop itself: ShowBalloon is called from background threads (apply passes, VM power outcomes,
        // config reloads), and a UI thread that is busy or paged out is what would hold the toast. Gated
        // at the post, so a disabled log costs one counter read on a path that runs at balloon rates.
        bool trace       = UiActivityLog.Logger.IsEnabled(LogLevel.Debug);
        long enqueuedAt  = trace ? Stopwatch.GetTimestamp() : 0;

        _ui.TryEnqueue(() =>
        {
            try
            {
                if (suppressWhenDashboardVisible && _dashboard is { } d && d.AppWindow.IsVisible) return;
                if (_trayIcon is null) return;   // nothing was shown — onShown must not claim otherwise

                // Both early returns are ABOVE this line on purpose: a suppressed or dropped balloon has
                // no latency to report, and timing one would put a "shown after N ms" line in the log for
                // a toast that never existed — the same overclaim onShown is documented to avoid.
                var queued        = trace ? Stopwatch.GetElapsedTime(enqueuedAt) : TimeSpan.Zero;
                long handoffStart = trace ? Stopwatch.GetTimestamp() : 0;

                _trayIcon.ShowNotification(
                    title: title,
                    message: message,
                    icon: isError ? H.NotifyIcon.Core.NotificationIcon.Error
                                  : H.NotifyIcon.Core.NotificationIcon.Info);

                // Re-checked rather than trusting `trace`: the level is live (issue #22) and may have been
                // turned down during the hop. Composing a line the switch is about to discard is the one
                // cost this instrumentation is not allowed to impose.
                if (trace && UiActivityLog.Logger.IsEnabled(LogLevel.Debug))
                    UiActivityLog.Logger.LogDebug("{Event}", LatencyLog.BalloonLine(
                        title, queued.TotalMilliseconds,
                        Stopwatch.GetElapsedTime(handoffStart).TotalMilliseconds));

                onShown?.Invoke();
            }
            catch (Exception ex) { LogCrash("Tray balloon", ex); }
        });
    }

    /// <summary>
    /// Rebuilds the tray tooltip from VmService's already-populated caches (no WMI call of its own)
    /// and posts it to the UI thread — but only when the visible text actually changed, since the
    /// dashboard's 2.5 s metrics loop also raises <see cref="VmService.StatusesChanged"/> and the
    /// tooltip content (switch + per-VM IPs) rarely moves. Never throws.
    /// </summary>
    private void PostTooltipFromCaches()
    {
        if (_vm is null || _config is null || _trayIcon is null) return;

        try
        {
            var tooltip = BuildTooltipText();
            lock (_tooltipLock)
            {
                if (tooltip == _lastTooltip) return;   // unchanged — skip the redundant UI post
                _lastTooltip = tooltip;
            }
            _ui.TryEnqueue(() => { if (_trayIcon is { } icon) icon.ToolTipText = tooltip; });
        }
        catch (Exception ex)
        {
            // Best-effort — never let a tooltip failure surface to the user.
            try { _ui.TryEnqueue(() => { if (_trayIcon is { } icon) icon.ToolTipText = AppInfo.Name; }); } catch { }
            _ = ex; // suppress unused-variable warning
        }
    }

    /// <summary>
    /// Assembles the tray hover tooltip (app name+version, the active virtual switch, each VM's first
    /// cached IPv4) from VmService's caches. Pure read — no WMI, no UI marshalling.
    ///
    /// A tray hover tooltip is plain Win32 text — <see cref="TaskbarIcon.TrayToolTip"/>'s rich
    /// WinUI-content mechanism does not reliably render on unpackaged WinUI 3 apps (confirmed via
    /// HavenDV/H.NotifyIcon issues #43/#91/#94 — it silently falls back to plain
    /// <see cref="TaskbarIcon.ToolTipText"/>). Colour emoji, not FontIcon glyphs, are how ChargeKeeper
    /// (this app's sibling) puts icons in its tray tooltip: the OS tooltip control renders emoji via
    /// the Segoe UI Emoji font fallback even inside a plain string. Same approach here.
    /// </summary>
    private string BuildTooltipText()
    {
        var applied = _monitor?.LastApplied;
        var vms = _config!.Current.IdentifiedVms;

        // No published result yet ⇒ the first evaluation is still in flight ⇒ the app is starting up
        // (issue #56). This is the ONLY thing a null LastApplied can mean: _lastApplied is set by the
        // first apply pass and never cleared, and the pass is scheduled at Start() with a 0 ms due time.
        var status = applied?.ApplyStatus ?? NetworkStatusUi.SwitchApplyStatus.Starting;

        // The switch row states the OUTCOME, not just the intended switch (issue #37): a hover after a
        // failed bind must not read as a plain, healthy "Switch: Bridged". Empty for a confirmed apply.
        // Both halves of the row are composed in NetworkStatusUi now — the name used to be built here as
        // `?? "No switch"`, which asserted an unlooked-at host for the whole startup window (issue #56).
        var switchName   = NetworkStatusUi.TooltipSwitchName(
            applied is null ? null : string.IsNullOrWhiteSpace(applied.SwitchName) ? applied.SwitchId : applied.SwitchName, status);
        // The hover is where someone looks first when a guest says it has no network, so the switch row
        // carries the uplink as well as the apply outcome.
        var uplink       = applied is null ? SwitchUplinkState.Unknown : UplinkOf(applied);
        var switchSuffix = NetworkStatusUi.TooltipSwitchSuffix(status, uplink);

        var lines = new System.Collections.Generic.List<string>
        {
            // 🖥 Desktop-computer + app + version. Bracketed per Espen's request; matches
            // ChargeKeeper's two-space gap before the version marker.
            TruncateLine($"\U0001F5A5 {AppInfo.Name}  [{AppInfo.Version}]", 63),
            // 🔀 twisted arrows (a network "switch" routing traffic) + the active virtual switch.
            // Chosen over the globe so it doesn't read as a generic computer icon and conveys
            // switching/spread. Avoid dark/low-contrast emoji (e.g. a plug) on the dark Win11
            // tooltip background — see ChargeKeeper's App.xaml.cs UpdateTooltip note.
            // ⚠️ replaces it when the apply didn't land, so the row reads as a problem at a glance
            // (issue #37). The switch NAME absorbs the truncation, never the failure suffix — a
            // long switch name must not be able to hide "— bind failed".
            //
            // Gated on IsFailure, not on "the suffix is non-empty" (issue #56). The two agreed only while
            // every non-Applied status was a failure; Starting has a suffix and is NOT a problem, so the
            // old test would have hung a warning triangle on a healthy app for its first 8 s — the tray's
            // loudest "something is wrong" marker, raised because nothing is wrong yet. IsFailure is the
            // one place that decides what counts as a problem; ask it rather than re-deriving from text.
            // ShowsAsProblem, not IsFailure (which it was until the uplink existed): a bridge with
            // nothing behind it classifies as a successful apply, so IsFailure alone left the row
            // unmarked for the one state the person is hovering to diagnose.
            TruncateLine($"{(NetworkStatusUi.ShowsAsProblem(status, uplink) ? "⚠️" : "\U0001F500")} Switch: {switchName}",
                         63 - switchSuffix.Length) + switchSuffix,
        };

        // A service that is not running is named (issue #114): with vmms down the VM rows below are gone,
        // and the tooltip should say why rather than simply fall silent.
        if (_services is not null)
            foreach (var kind in Models.HyperVServiceNames.All)
            {
                var serviceState = _services.State(kind);
                if (serviceState is Models.HyperVServiceState.Running or Models.HyperVServiceState.Unknown) continue;
                lines.Add(TruncateLine(
                    $"⏸ {Models.HyperVServiceNames.DisplayName(kind)}: {Models.HyperVServiceNames.StateText(serviceState)}", 63));
            }

        // IP rows are budgeted before the running line and only whole rows are kept: a cut address is a wrong one.
        int used = string.Join("\n", lines).Length;
        var ipRows = new System.Collections.Generic.List<string>();
        int vmsWithIp = 0;
        foreach (var vm in vms)
        {
            if (_vm!.GetCachedVmIp(vm.Id) is { } ip)
            {
                var row = TruncateLine($"\U0001F4E6 {vm.Shown}: {ip}", 63);   // 📦 box (VM) — distinct from the 🖥 app row; one row per VM with a known IP
                if (ipRows.Count == vmsWithIp && used + 1 + row.Length <= 127)
                {
                    ipRows.Add(row);
                    used += 1 + row.Length;
                }
                vmsWithIp++;
            }
        }

        var running = RunningMachineNames();
        if (running.Count > 0 && RunningLine(running, 127 - used - 1) is { } runningLine)
            lines.Add(runningLine);
        lines.AddRange(ipRows);
        // Diagnostic breadcrumb: a configured VM with no cached IP is silently omitted from the
        // tooltip above (by design — there's no "IP unknown" placeholder), which makes a report
        // like "the VM is running but its IP never shows" otherwise unfalsifiable from the log
        // alone. This line gives a next occurrence something concrete to compare against
        // VmService's own state/summary logging.
        if (vms.Count > 0 && vmsWithIp < vms.Count)
            _loggerFactory?.CreateLogger("App").LogDebug(
                "Tooltip: {WithIp}/{Total} configured VM(s) have a cached guest IP (switch: {Switch})",
                vmsWithIp, vms.Count, switchName);

        return ClampTooltip(string.Join("\n", lines));
    }

    /// <summary>Managed machines that are running or paused, by their current names. None before the first
    /// read and while the management service is down, so the screen never stays lit on a stale list.</summary>
    private List<string> RunningMachineNames()
    {
        if (_vm is not { ServiceAvailable: true } || _vm.GetCachedStatuses() is not { } statuses || _config is null) return [];
        var managed = _config.Current.IdentifiedVms;
        return [.. statuses.Where(s => (s.IsRunning || s.IsPaused) && managed.Any(v => HostIdentity.Same(v.Id, s.Id)))
                           .Select(s => string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name)];
    }

    // Whole names or a count, never a cut name, which could read as a different machine.
    private static string? RunningLine(IReadOnlyList<string> names, int budget)
    {
        var line = $"▶ Running: {string.Join(", ", names)}";
        if (line.Length <= budget) return line;
        line = $"▶ Running: {names.Count} {(names.Count == 1 ? "machine" : "machines")}";
        return line.Length <= budget ? line : null;
    }

    /// <summary>
    /// Enforces the Win32 balloon-tip 127-UTF-16-char hard limit without severing a surrogate pair
    /// (the emoji rows are 2 UTF-16 code units each) — a bare index-cut can corrupt the tail glyph.
    /// </summary>
    private static string ClampTooltip(string tooltip)
    {
        const int maxTipLength = 127;
        if (tooltip.Length <= maxTipLength) return tooltip;
        int cut = maxTipLength - 1;   // leave room for the ellipsis
        if (char.IsHighSurrogate(tooltip[cut - 1])) cut--;
        return string.Concat(tooltip.AsSpan(0, cut), "…");
    }

    /// <summary>
    /// Slow safety-net refresh, retained after issue #16's move to an event-driven tooltip. VM state
    /// changes are now pushed by <see cref="VmService.SubscribeStateWatcher"/>; this loop exists only
    /// for the input no cheap Hyper-V event can push — a guest DHCP <b>IP</b> that appears or changes
    /// with no VM state transition (Msvm_ComputerSystem raises no event for it). Each tick just
    /// refreshes VmService's caches; the resulting <see cref="VmService.StatusesChanged"/> re-posts
    /// the tooltip via <see cref="OnVmStatuses"/>. Kept at 60 s so IP-appearance latency is no worse
    /// than before; it could be lengthened to trim idle cost at the price of slower IP appearance.
    /// Runs until the process exits; never throws (RefreshOnceAsync swallows its own failures).
    /// </summary>
    private async Task TooltipRefreshLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        while (await timer.WaitForNextTickAsync())
            if (_vm is not null) await _vm.RefreshOnceAsync();
    }

    /// <summary>
    /// Pre-warms the VM discovery cache on startup so the first right-click menu open is
    /// instant.  Calls <see cref="TrayMenu.RefreshState"/> once the cache is populated.
    /// </summary>
    private async Task PreWarmVmCacheAsync()
    {
        if (_vm is null || _menu is null) return;
        try
        {
            await _vm.RefreshOnceAsync().ConfigureAwait(false);
            // Cache is now populated — rebuild the menu on the UI thread so any previously
            // shown "Loading VMs…" placeholder is replaced with the real VM list.
            _ui.TryEnqueue(() => _menu.RefreshState());
        }
        catch { /* non-fatal — menu will retry on next right-click */ }
    }

    /// <summary>
    /// Runs a silent update check in the background. If a newer release exists on GitHub the tray
    /// menu badge is set on the UI thread. Network / parse failures are swallowed.
    ///
    /// <para>A check and nothing else: no download, no dialog, no installer. The badge it raises
    /// opens the release page, and the only path that fetches and runs an installer is the explicit
    /// "Check for updates", which asks first. This app never replaces itself without being asked.</para>
    /// </summary>
    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (_update is null || _menu is null) return;
        try
        {
            var result = await _update.CheckAsync().ConfigureAwait(false);
            if (result.Outcome == ZeroZero.Update.UpdateCheckOutcome.UpdateAvailable)
                _ui.TryEnqueue(() => _menu.SetUpdateBadge(result));
        }
        catch { /* never surface a background check failure */ }
    }

    /// <summary>
    /// A short while after startup (once initial binding has settled), collapses any duplicate
    /// host vNICs on the rule switches back to one (see <see cref="HyperVManager.RepairHostVNicAsync"/>),
    /// repairing the "host offline but VM online" state a prior dock cycle may have left behind.
    /// Best-effort; all failures are swallowed.
    /// </summary>
    private async Task HealSwitchOrphansOnStartupAsync()
    {
        if (_hyperV is null || _config is null) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            foreach (var sw in _config.Current.RuleSwitches.ToList())
                await _hyperV.RepairHostVNicAsync(sw).ConfigureAwait(false);
        }
        catch { /* best-effort cleanup; never surface */ }
    }

    /// <summary>
    /// Composes the MQTT session alongside the other long-lived services (issue #75). Hand-rolled, like
    /// every other service here — there is no container.
    ///
    /// <para>The two host-network commands run the same <see cref="NetworkActions"/> bodies the tray and
    /// Settings use, so a remote button gets the hard-won behaviour rather than a re-derived copy. Their
    /// outcome reports go to mqtt.log rather than to a tray balloon: the desktop has nobody waiting on
    /// the answer. For the same reason they ask nothing before the host's network drops: a question on
    /// an unattended desktop would hold the command until someone happened by.</para>
    /// </summary>
    private void StartMqtt(ILogger mqttLog)
    {
        var actions = new NetworkActions(_config!, _monitor!, _hyperV!,
            (title, message, isError) => mqttLog.Log(isError ? LogLevel.Warning : LogLevel.Information,
                                                     "{Title}: {Message}", title, message));

        _mqtt = new MqttService(_config!, _monitor!, _vm!, _hyperV!, _serviceControl!, mqttLog, AppInfo.Version,
                                _ => actions.ReCheckNetworkAsync(askBeforeRebind: false),
                                _ => actions.RepairHostNetworkingAsync(askFirst: false),
                                AppInfo.DataDir);
        _mqtt.Start();
    }

    /// <summary>Truncates <paramref name="line"/> to <paramref name="maxLen"/> chars, appending "…" if trimmed.</summary>
    private static string TruncateLine(string line, int maxLen) =>
        line.Length <= maxLen ? line : line[..(maxLen - 1)] + "…";

    /// <summary>Swaps the tray icon to the given state, disposing the previous one. The state is decided
    /// by <see cref="NetworkStatusUi.IconFor"/> from the apply OUTCOME — never inferred here.</summary>
    private void SetTrayIcon(TrayIconState state)
    {
        _glyphState = state;
        RefreshTrayIcon();
    }

    /// <summary>Paints the glyph for the network state, its screen lit while a machine runs, with the progress ring
    /// while an operation runs. UI thread.</summary>
    private void RefreshTrayIcon()
    {
        if (_trayIcon is null) return;
        _progress.Expire(DateTime.UtcNow);
        ProgressRing? ring = !_progress.Active ? null
            : _progress.Percent is { } percent ? new ProgressRing(percent)
            : new ProgressRing(null, _ringFrame);
        bool running = RunningMachineNames().Count > 0;

        if (ring is null) _ringTimer?.Stop();
        else StartRingTimer(animating: ring.Value.Percent is null);

        // Repaints only when what is shown changes, not on every progress event.
        var shown = (_glyphState, ring, running);
        if (_paintedIcon == shown) return;

        var next = ring is { } r ? IconGenerator.CreateIcon(_glyphState, r, running)
                                 : new System.Drawing.Icon(IconGenerator.GenerateAndSave(_exeDir, _glyphState, running));
        try { _trayIcon.Icon = next; }
        catch { next.Dispose(); throw; }

        // Recorded only once shown, so a failed paint is retried on the next refresh.
        var previous = _iconImage;
        _iconImage   = next;
        _paintedIcon = shown;
        previous?.Dispose();
        _dashboard?.SetStatusIcon(_glyphState, ring, running);
    }

    // A percentage ring needs no animation, so its slow tick only drives Expire.
    private void StartRingTimer(bool animating)
    {
        var interval = animating ? TimeSpan.FromMilliseconds(400) : TimeSpan.FromSeconds(5);
        if (_ringTimer is null)
        {
            _ringTimer = _ui.CreateTimer();
            _ringTimer.Tick += OnRingTick;
        }
        if (_ringTimer.Interval != interval)
        {
            _ringTimer.Stop();
            _ringTimer.Interval = interval;
        }
        if (!_ringTimer.IsRunning) _ringTimer.Start();
    }

    private void OnRingTick(DispatcherQueueTimer sender, object args)
    {
        _ringFrame = (_ringFrame + 1) % IconGenerator.IndeterminateFrames;
        try { RefreshTrayIcon(); }
        catch (Exception ex) { LogCrash("Tray progress ring", ex); }
    }

    private void OnVmOperationRing(Models.VmOperationProgress p) => _ui.TryEnqueue(() =>
    {
        _progress.Update(p, DateTime.UtcNow);
        try { RefreshTrayIcon(); }
        catch (Exception ex) { LogCrash("Tray progress ring", ex); }
    });

    // ── Dashboard ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates the dashboard popup. Normally kept alive for the app's lifetime — the window cancels
    /// close requests and hides instead (see <see cref="DashboardWindow.AllowClose"/>), so every
    /// open reuses the already-composed window and never shows the Mica white-flash. Priming does an
    /// off-screen first-composition to kill the flash on the very first open; a lazy recreation
    /// after a GPU-reset destroy skips priming (it's about to be shown anyway).
    /// </summary>
    private void CreateDashboard(bool prime)
    {
        // The dashboard's Connect / Start & Connect report a failed switch bind through the same balloon
        // channel the tray's network actions use (issue #45), with suppression off for the same reason:
        // it answers a button the user just clicked, and the dashboard is visible by definition when
        // they click it, so the default suppress-when-visible would swallow the report.
        _dashboard = new DashboardWindow(_config!, _monitor!, _hyperV!, _vm!, _serviceControl!,
                                         (title, message, isError) =>
                                             ShowBalloon(title, message, isError, suppressWhenDashboardVisible: false),
                                         _menu!.ShowSettings);   // issue #79 — same singleton the tray menu opens
        _dashboard.Closed += (_, _) => _dashboard = null;
        if (_paintedIcon is { } painted) _dashboard.SetStatusIcon(painted.Item1, painted.Item2, painted.Running);
        if (prime) _dashboard.Prime();
    }

    private void ToggleDashboard()
    {
        // Normally a primed singleton; but a GPU/compositor reset can destroy its window out from
        // under us (Closed → _dashboard = null). Recreate it so the tray click still works — the
        // process itself survives via OnExplicitShutdown.
        if (_dashboard is null) CreateDashboard(prime: false);
        var dash = _dashboard!;   // CreateDashboard just assigned it

        if (dash.AppWindow.IsVisible)
            dash.HideWindow();
        else if (!dash.HiddenByThisClick)
            // HiddenByThisClick filters out exactly one case: the tray click that is itself
            // the deactivation that just auto-hid the popup (that click means "close", not
            // "reopen").  Any other click — including a quick dismiss-elsewhere-then-tray
            // sequence — shows the window.
            dash.ShowNearTray();
    }

    // ── Lifecycle ───────────────────────────────────────────────────────────────

    private void OnExit()
    {
        // User-initiated exit is deliberate — the relaunch hook must NOT bring the app back.
        AppLifecycle.MarkDeliberateExit();
        // Let the persistent dashboard actually close now (it otherwise cancels close → hide).
        if (_dashboard is not null) _dashboard.AllowClose = true;

        // Detaching is synchronous here, so no event reaches a torn-down session below. The teardown it
        // starts publishes offline and blocks for up to ~3 s, so it runs on the pool and is joined
        // before the logger factory goes — it logs.
        var mqttTeardown = _mqtt?.BeginDisposeAsync();

        _ringTimer?.Stop();
        _trayIcon?.Dispose();
        _trayIcon = null;   // stops refreshes still queued on the UI thread
        _iconImage?.Dispose();
        _iconImage = null;
        _monitor?.Dispose();
        _services?.Dispose();
        _vm?.Dispose();
        _config?.Dispose();
        _hyperV?.Dispose();
        _update?.Dispose();
        try { mqttTeardown?.Wait(MqttService.TeardownBudget); } catch { /* never hold the exit on it */ }
        _loggerFactory?.Dispose();
        Exit();
    }
}
