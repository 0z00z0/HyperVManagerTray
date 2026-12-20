using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using HyperVManagerTray.Helpers;
using HyperVManagerTray.Models;
using HyperVManagerTray.Services;
using ZeroZero.Win32;
using TrayRing = HyperVManagerTray.Helpers.ProgressRing;

namespace HyperVManagerTray.UI;

/// <summary>
/// Borderless Mica popup: host-network status card on top, then a control card per configured
/// VM (current switch/rule, state, CPU / memory / VHD meters, power buttons).  Appears
/// bottom-right above the taskbar and auto-dismisses when it loses focus.  VM status/metrics come
/// from <see cref="VmService"/> (WMI event watcher + a metrics loop) only while this window is
/// subscribed (<see cref="SubscribeMetricsIfNeeded"/>/<see cref="UnsubscribeMetricsIfNeeded"/>),
/// so a closed dashboard costs nothing.
/// </summary>
public sealed partial class DashboardWindow : Window
{
    private const int EdgeMargin = 12;

    // Font sizes of the two card rows DashboardSizing reasons about. Named because the sizing
    // arithmetic and the TextBlocks must agree by construction: a literal changed in one place and
    // not the other would mis-measure the row and hand it the wrong tooltip decision.
    private const double TitleFontSize    = 12;   // VM name (header, Star column)
    private const double ValueFontSize    = 12;   // the dashboard's unified right-column value size
    private const double SubtitleFontSize = 10;   // "switch · rule" (sub-row, Star column)

    /// <summary>Gap between a sub-row's subtitle and its IP — the IP label's left margin.</summary>
    private const double SubRowGap = 8;

    /// <summary>The header row's title and state labels sit in adjacent columns with no spacing.</summary>
    private const double HeaderGap = 0;

    // Cold boot under host load can legitimately take a while; long enough to cover that without
    // hanging the "Start & Connect" button indefinitely if the VM is unusually slow to report in.
    private static readonly TimeSpan StartAndConnectTimeout = TimeSpan.FromSeconds(45);

    private readonly ConfigManager  _config;
    private readonly NetworkMonitor _monitor;
    private readonly HyperVManager  _hyperV;   // VM-NIC connect / switch binding (native WMI)
    private readonly VmService      _vm;       // status/metrics/power/IPs (WMI, event-driven)
    // The two Hyper-V services' states and the start/stop flows over them (issue #114).
    private readonly HyperVServiceMonitor _services;
    private readonly HyperVServiceActions _serviceActions;
    // VMs whose Start is first bringing a stopped service up; their card shows it and its button waits.
    private readonly HashSet<string> _startingViaService = new(StringComparer.OrdinalIgnoreCase);
    // Tray balloon (title, message, isError) — owned by App, which holds the TaskbarIcon; the same
    // channel TrayMenu/NetworkActions report through (issue #37), and passed with the same
    // suppressWhenDashboardVisible:false semantics. See ConnectAsync for why suppression must be off.
    private readonly Action<string, string, bool> _notify;
    // TrayMenu.ShowSettings (issue #79) — reuses its exact singleton guard/construction path rather
    // than opening a second SettingsWindow.
    private readonly Action _showSettings;
    private readonly NetworkActions _network;   // the tray's "Re-check network now", shared

    // One full turn at least, so a check that takes milliseconds is still seen.
    private static readonly TimeSpan MinSpin = TimeSpan.FromSeconds(1);
    private readonly Storyboard _spin = new() { RepeatBehavior = RepeatBehavior.Forever };
    private bool _checkRunning;
    private bool _spinning;
    private DateTime _spinStartedUtc;

    private IReadOnlyList<VmStatus> _latest = [];
    // In-flight/failed power-op message per VM, overlaid on the card's state label (optimistic
    // "Requesting start…", live "Saving (47%)…", or a sticky "Failed: not enough memory").
    private readonly Dictionary<string, VmOperationProgress> _op = new(StringComparer.OrdinalIgnoreCase);
    // When each VM's current _op entry was last (re)set, so an overlay that never clears on its own can
    // be aged out: any operation stuck in the Running phase, such as a hung or cancelled graceful
    // Shutdown (issue #30, finding 1). See VmStateUi.IsOverlayExpired.
    private readonly Dictionary<string, DateTime> _opSince = new(StringComparer.OrdinalIgnoreCase);
    // Per-VM display state that bridges the gaps in the live WMI read. Each entry is (Name, HoldUntil):
    //   • HoldUntil in the FUTURE → an op just succeeded and we HOLD Name (its achieved state) until the
    //     lagging EnabledState catches up or the short grace expires, so a stale pre-op read can't flip
    //     the label back (e.g. a completed Pause briefly showing "Running"). A diverged reality (a
    //     shutdown cancelled in the guest) wins once the grace lapses. Makes the card jump straight to
    //     the achieved state on success.
    //   • HoldUntil in the PAST → Name is just the last state we could actually name, shown as a
    //     fallback while EnabledState is briefly unpopulated/"Unknown" after an op settles (the window
    //     where MMC's own State/Status columns also blank), so the label never goes blank.
    private readonly Dictionary<string, (string Name, DateTime HoldUntil)> _effectiveState = new(StringComparer.OrdinalIgnoreCase);
    private bool _metricsOn;   // true while subscribed to VmService metrics (dashboard shown)
    private bool _priming;     // true during the off-screen composition warm-up (see Prime)

    // The popup's current content width (DIP) and the same value before the screen cap — set by
    // ResizeAndPlace, read by the per-tick value path to decide tooltips without a layout pass.
    private double _contentWidth = DashboardSizing.MinContentWidth;
    private double _bandedWidth  = DashboardSizing.MinContentWidth;

    /// <summary>
    /// When false (the default), a close request (Alt+F4, etc.) is cancelled and the window is
    /// hidden instead of destroyed — so the primed, already-composed window is reused on the next
    /// open and never shows the Mica white-flash.  App sets this true at shutdown so the app can
    /// actually exit.
    /// </summary>
    public bool AllowClose { get; set; }

    // ── Same-click detection ────────────────────────────────────────────────────
    // Clicking the tray icon while the popup is open first deactivates it (auto-hide),
    // then delivers the click command — without a guard that click would instantly
    // re-show the window it just toggled closed.  Time alone can't tell that apart from
    // a genuine quick re-open (dismiss by clicking the desktop, then click the tray), so
    // we also require the cursor to still be where it was when the hide happened: for
    // the click-through case both events come from the same physical click (distance≈0);
    // for a real re-open the cursor has travelled from the dismiss point to the tray.
    private const int SameClickMs       = 400;
    private const int SameClickRadiusPx = 24;

    private DateTime  _hiddenAtUtc = DateTime.MinValue;
    private (int X, int Y) _hiddenCursor = (int.MinValue, int.MinValue);

    /// <summary>True when the tray click being handled is the same physical click that just auto-hid this window.</summary>
    public bool HiddenByThisClick
    {
        get
        {
            if ((DateTime.UtcNow - _hiddenAtUtc).TotalMilliseconds > SameClickMs) return false;
            var (x, y) = NativeMethods.GetCursorPosition();
            return Math.Abs(x - _hiddenCursor.X) <= SameClickRadiusPx
                && Math.Abs(y - _hiddenCursor.Y) <= SameClickRadiusPx;
        }
    }

    public DashboardWindow(ConfigManager config, NetworkMonitor monitor, HyperVManager hyperV, VmService vm,
                           HyperVServiceControl services,
                           Action<string, string, bool> notify, Action openSettings)
    {
        _config       = config;
        _monitor      = monitor;
        _hyperV       = hyperV;
        _vm           = vm;
        _services     = services.Monitor;
        _notify       = notify;
        _showSettings = openSettings;
        _serviceActions = new HyperVServiceActions(services, notify);
        _network        = new NetworkActions(config, monitor, hyperV, notify);

        InitializeComponent();
        TitleText.Text = AppInfo.Name;   // issue #42 — never the MMC snap-in's name
        ConfigureWindowChrome();
        BuildServiceRows();

        var turn = new DoubleAnimation { From = 0, To = 360, Duration = new Duration(MinSpin) };
        Storyboard.SetTarget(turn, RecheckRotation);
        Storyboard.SetTargetProperty(turn, "Angle");
        _spin.Children.Add(turn);
        UpdateRecheck();

        _vm.StatusesChanged   += OnVmStatusesChanged;
        _vm.OperationProgress += OnVmOperationProgress;
        _vm.AddressRenewalChanged += OnAddressRenewalChanged;
        _services.StateChanged += OnServiceStateChanged;
        _monitor.CheckRunning += OnCheckRunning;

        // A move to a monitor with another scale needs the icon at that monitor's pixel size.
        Root.Loaded += (_, _) => Root.XamlRoot.Changed += (_, _) => PaintStatusIcon();
        Activated       += OnActivated;
        AppWindow.Closing += OnAppWindowClosing;
        Closed    += (_, _) =>
        {
            UnsubscribeMetricsIfNeeded();
            _vm.StatusesChanged   -= OnVmStatusesChanged;
            _vm.OperationProgress -= OnVmOperationProgress;
            _vm.AddressRenewalChanged -= OnAddressRenewalChanged;
            _services.StateChanged -= OnServiceStateChanged;
            _monitor.CheckRunning -= OnCheckRunning;
        };
    }

    /// <summary>Hides (rather than destroys) the popup on a close request, unless <see cref="AllowClose"/>
    /// is set — keeps the primed window alive so reopening never white-flashes.</summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (AllowClose) return;
        args.Cancel = true;
        HideWindow();
    }

    // ── Public surface ──────────────────────────────────────────────────────────

    public void ShowNearTray()
    {
        UiActivityLog.Logger.LogInformation("Window: Dashboard shown");
        Refresh();
        ResizeAndPlace();
        AppWindow.Show();
        PaintStatusIcon();
        UpdateRecheck();
        Activate();
    }

    // What the tray shows, and what this header last painted at which pixel size, so a ring tick
    // that changes nothing, or arrives while the window is hidden, renders nothing.
    private (TrayIconState State, TrayRing? Ring, bool Running)? _statusIcon;
    private ((TrayIconState, TrayRing?, bool) Shown, int Size)? _statusPainted;

    /// <summary>Called by App (UI thread) with what the tray icon shows, whenever that changes.</summary>
    internal void SetStatusIcon(TrayIconState state, TrayRing? ring, bool running)
    {
        _statusIcon = (state, ring, running);
        PaintStatusIcon();
    }

    private void PaintStatusIcon()
    {
        if (_statusIcon is not { } shown || _priming || !AppWindow.IsVisible) return;
        // Device pixels, so the glyph's pixel snapping survives display scaling.
        int size = (int)Math.Round(StatusIcon.Width * (Root.XamlRoot?.RasterizationScale ?? 1.0));
        if (_statusPainted == (shown, size)) return;

        using var bmp = IconGenerator.RenderIcon(size, shown.State, shown.Ring, shown.Running);
        var pixels = new byte[size * size * 4];
        // WriteableBitmap takes premultiplied BGRA, which is PArgb's memory layout.
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, size, size),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        try { System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
        finally { bmp.UnlockBits(data); }

        var target = StatusIcon.Source is WriteableBitmap wb && wb.PixelWidth == size ? wb : new WriteableBitmap(size, size);
        using (var stream = target.PixelBuffer.AsStream()) stream.Write(pixels);
        target.Invalidate();
        StatusIcon.Source = target;
        _statusPainted = (shown, size);
    }

    public void HideWindow()
    {
        UiActivityLog.Logger.LogInformation("Window: Dashboard hidden");
        UnsubscribeMetricsIfNeeded();
        _hiddenAtUtc  = DateTime.UtcNow;
        _hiddenCursor = NativeMethods.GetCursorPosition();
        AppWindow.Hide();
        _spinning = false;
        _spin.Stop();
    }

    /// <summary>Settings cog (issue #79) — hands off to TrayMenu.ShowSettings's own singleton guard.</summary>
    private void OnSettingsButton(object sender, RoutedEventArgs e)
    {
        UiActivityLog.Logger.LogInformation("Dashboard: Settings");
        _showSettings();
    }

    private void OnRecheckButton(object sender, RoutedEventArgs e)
    {
        UiActivityLog.Logger.LogInformation("Dashboard: Re-check network now");
        _ = _network.ReCheckNetworkAsync();
    }

    /// <summary><see cref="NetworkMonitor.CheckRunning"/> (background thread).</summary>
    private void OnCheckRunning(bool running) => DispatcherQueue.TryEnqueue(() =>
    {
        _checkRunning = running;
        UpdateRecheck();
    });

    /// <summary>Hover text and accessible name with the last check's time; spins only while shown.</summary>
    private void UpdateRecheck()
    {
        var text = "Re-check network";
        if (_monitor.LastCheckedAt is { } at)
        {
            var culture = CultureInfo.CurrentCulture;
            var time = at.ToString("HH:mm:ss", culture);   // HH: 24-hour; ':' takes the culture's separator
            text += at.Date == DateTime.Today
                ? $" · last check {time}"
                : $" · last check {at.ToString("d", culture)} {time}";
        }
        ToolTipService.SetToolTip(RecheckButton, text);
        AutomationProperties.SetName(RecheckButton, text);

        bool spin = _checkRunning && !_priming && AppWindow.IsVisible;
        if (spin && !_spinning)
        {
            _spinning = true;
            _spinStartedUtc = DateTime.UtcNow;
            _spin.Begin();
        }
        else if (!spin && _spinning)
        {
            var left = MinSpin - (DateTime.UtcNow - _spinStartedUtc);
            if (left > TimeSpan.Zero && AppWindow.IsVisible)
                _ = Task.Delay(left).ContinueWith(_ => DispatcherQueue.TryEnqueue(UpdateRecheck), TaskScheduler.Default);
            else
            {
                _spinning = false;
                _spin.Stop();
            }
        }
    }

    private void SubscribeMetricsIfNeeded()
    {
        if (_metricsOn) return;
        _metricsOn = true;
        _vm.SubscribeMetrics();
    }

    private void UnsubscribeMetricsIfNeeded()
    {
        if (!_metricsOn) return;
        _metricsOn = false;
        _vm.UnsubscribeMetrics();
    }

    /// <summary>
    /// One-time, off-screen composition warm-up to eliminate the white flash on first open.
    /// A Mica window paints its HWND white for the first frame before the backdrop composes;
    /// doing that first frame here (tiny and far off-screen, so it's invisible) means the first
    /// real <see cref="ShowNearTray"/> reuses an already-composed window and never flashes.
    /// Call once, on the UI thread, at startup.
    /// </summary>
    public void Prime()
    {
        _priming = true;   // suppress OnActivated's timer/load + auto-hide during the warm-up
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1, 1));
        AppWindow.Move(new Windows.Graphics.PointInt32(-32000, -32000));
        AppWindow.Show();
        // Hide after a frame has composed (low priority runs post-render), then arm for real use.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            AppWindow.Hide();
            _priming = false;
        });
    }

    /// <summary>Called by App (UI thread) when a switch change is applied.</summary>
    public void OnSwitchApplied(MatchResult result)
    {
        ApplyHostStatus(result);

        // The VM sub-row's subtitle embeds LastApplied.RuleName (see Subtitle()), and THIS event is what
        // changes that rule — so it changes what every VM sub-row has to show, and with it the popup's
        // width requirement. Refresh the subtitles from the new rule and re-size. Without this the popup
        // keeps the width it computed before the rule name was known, and the sub-row truncates under an
        // un-grown window until the next VM status tick happens to correct it — the width lagging the
        // content it is supposed to size to (issue #59). ResizeAndPlace re-reads these subtitles and
        // re-applies the tooltips, so the truncation guarantee follows the new width too.
        foreach (var card in _cards.Values)
            ApplySubtitle(card.Subtitle, card.VmId, ShownStatus(_latest, card.VmId));

        if (AppWindow.IsVisible) ResizeAndPlace();
    }

    // ── Window chrome / placement ───────────────────────────────────────────────

    private void ConfigureWindowChrome()
    {
        ZeroZero.Controls.WinUI.SwitcherVisibility.TrySet(AppWindow, false);
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        presenter.IsResizable   = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
    }

    /// <summary>
    /// Every row whose Star text can outgrow its slot, paired with the bounded value beside it — the
    /// input to <see cref="DashboardSizing"/>. Read from the live TextBlocks rather than recomputed
    /// from status, so what is measured is exactly what is on screen.
    /// </summary>
    private IEnumerable<SplitRow> SplitRows()
    {
        foreach (var card in _cards.Values)
        {
            yield return new SplitRow(card.Title.Text,    TitleFontSize,    card.State.Text, ValueFontSize, HeaderGap);
            yield return new SplitRow(card.Subtitle.Text, SubtitleFontSize, card.Ip.Text,    ValueFontSize, SubRowGap);
        }
    }

    /// <summary>
    /// Applies the width decision's consequence to each row: the full value as a tooltip on anything
    /// that truncates at <paramref name="contentWidth"/>, and no tooltip on anything that doesn't.
    ///
    /// <para>Both halves matter. Assigning whatever <see cref="DashboardSizing.LeftTooltip"/> returns —
    /// including its null — means a value that stops truncating (the window grew, the IP went away,
    /// the VM was renamed) also loses the tooltip it no longer needs, instead of keeping a stale one.
    /// This method never decides truncation itself; that lives in one place on purpose.</para>
    /// </summary>
    private void ApplyRowTooltips(double contentWidth)
    {
        foreach (var card in _cards.Values)
        {
            SetTooltip(card.Title,
                new SplitRow(card.Title.Text, TitleFontSize, card.State.Text, ValueFontSize, HeaderGap), contentWidth);
            SetTooltip(card.Subtitle,
                new SplitRow(card.Subtitle.Text, SubtitleFontSize, card.Ip.Text, ValueFontSize, SubRowGap), contentWidth);
        }

        static void SetTooltip(TextBlock target, SplitRow row, double contentWidth) =>
            ToolTipService.SetToolTip(target, DashboardSizing.LeftTooltip(row, contentWidth));
    }

    /// <summary>
    /// Sizes the popup to its content and parks it above the tray.
    ///
    /// <para><b>Width is a band, not a pin</b> (issue #57): the content takes what it needs between
    /// <see cref="DashboardSizing.MinContentWidth"/> and <see cref="DashboardSizing.MaxContentWidth"/>,
    /// and only past the cap does a value truncate — with its full text on a tooltip.</para>
    ///
    /// <para><b>Why the width is computed, not measured.</b> The obvious implementation — measure
    /// <c>Root</c> at 480 and take its DesiredSize — cannot work here. Every card row is a Grid with a
    /// <c>Star</c> column, and a Star column consumes whatever width it is offered, so <c>Root</c>
    /// measured against 480 reports 480 no matter how short the VM names are. It would pin the popup
    /// to the cap rather than autosize it. The width therefore comes from the content's own text
    /// metrics, which the brand mono face makes exact (see <see cref="DashboardSizing"/>); HEIGHT is
    /// still derived by measuring, because nothing here stretches vertically.</para>
    ///
    /// <para><b>Staying on screen at any DPI.</b> The band is in DIP and multiplied by the CURSOR
    /// monitor's own scale, so the popup is 480 px wide at 100 % and 840 px at 175 % — the mixed-DPI
    /// case. Width is capped to the work area (in DIP, before scaling) exactly as height already was,
    /// so <c>work.Right - w - margin</c> cannot fall left of the work area no matter how wide the
    /// content wants to be. The popup is re-placed on every open and whenever a card's layout changes,
    /// so it re-reads the scale of the monitor it is actually appearing on.</para>
    /// </summary>
    private void ResizeAndPlace()
    {
        var (work, scale) = NativeMethods.GetCursorMonitorMetrics();

        int margin = (int)Math.Ceiling(EdgeMargin * scale);
        int maxW   = work.Right  - work.Left - margin * 2;
        int maxH   = work.Bottom - work.Top  - margin * 2;

        double required     = DashboardSizing.RequiredContentWidth(SplitRows());
        _bandedWidth        = DashboardSizing.ContentWidth(required, screenLimit: 0);
        double contentWidth = DashboardSizing.ContentWidth(required, screenLimit: maxW / scale);
        _contentWidth       = contentWidth;

        // Tooltips are decided against the width actually chosen — including one narrowed by the
        // screen cap — so a value truncated by a small display is reachable too.
        ApplyRowTooltips(contentWidth);

        Root.Width = contentWidth;
        Root.Measure(new Size(contentWidth, double.PositiveInfinity));
        double contentHeight = Root.DesiredSize.Height;

        int w = Math.Min((int)Math.Ceiling(contentWidth  * scale), maxW);
        int h = Math.Min((int)Math.Ceiling(contentHeight * scale), maxH);

        AppWindow.Resize(new Windows.Graphics.SizeInt32(w, h));
        AppWindow.Move(new Windows.Graphics.PointInt32(work.Right - w - margin, work.Bottom - h - margin));
    }

    /// <summary>
    /// Losing focus hides this window. A short-lived window of this app's own on screen holds it
    /// open instead: the update window opens in front of whatever is there, and without this the
    /// dashboard would vanish the moment an update question appeared above it — the same trap the
    /// shared About window answers with the same question.
    ///
    /// <para>A window hidden while a transient one was open is deliberately not reconsidered when
    /// the last one closes; it stays until the user looks away again.</para>
    /// </summary>
    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        if (_priming) return;   // ignore activation churn during the off-screen warm-up

        if (e.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (TransientWindows.AnyOpen) return;
            HideWindow();
        }
        else
            SubscribeMetricsIfNeeded();   // triggers an immediate refresh (see VmService.SubscribeMetrics)
    }

    // ── Host network card ───────────────────────────────────────────────────────

    private void Refresh()
    {
        // Never evaluate the network synchronously here — GetAllNetworkInterfaces() +
        // GetIPProperties() can block the UI thread for hundreds of ms, delaying the
        // window's appearance.  LastApplied is populated by NetworkMonitor's immediate
        // startup evaluation; until it lands, the host card keeps its placeholder text
        // and OnSwitchApplied fills it in moments later.
        if (_monitor.LastApplied is { } result) ApplyHostStatus(result);

        // First open only: build placeholder "Updating" cards so the popup opens at full
        // size instead of growing when data arrives.  On later opens the cards from the
        // previous session are still present (the window is hidden, never closed) and
        // OnActivated's SubscribeMetricsIfNeeded triggers an immediate VmService refresh
        // that repopulates them via OnVmStatusesChanged.
        if (VmPanel.Children.Count == 0) BuildCards([]);
    }

    /// <summary>
    /// Fills the HOST NETWORK card. The Rule row reports the apply OUTCOME, not just the matched rule
    /// (issue #37): a failed bind/reconnect renders as e.g. "Office LAN — bind failed" in red, the same
    /// way a VM card overlays "Failed: …". Before #37 this card showed the rule's intent unconditionally,
    /// so it claimed the bridged rule was in force while the VM was still on the old switch.
    /// </summary>
    private void ApplyHostStatus(MatchResult result)
    {
        var uplink = HostUplink(result);
        _hostUplinkShown = uplink;
        RuleText.Text = NetworkStatusUi.RuleRowText(result.RuleName, result.ApplyStatus, uplink);

        // Red on failure; on recovery CLEAR the local value rather than re-assigning a captured brush,
        // so the row falls back to RowValueStyle's {ThemeResource TextFillColorPrimaryBrush} and keeps
        // tracking light/dark. Assigning a captured brush would pin a hard local value and freeze this
        // one row's colour across a theme switch.
        if (NetworkStatusUi.ShowsAsProblem(result.ApplyStatus, uplink))
            RuleText.Foreground = AppColors.IndicatorRedBrush;
        else
            RuleText.ClearValue(TextBlock.ForegroundProperty);

        AdapterText.Text = NetworkStatusUi.HostAdapterRowText(result.HostAdapterName);
        IpText.Text      = result.HostIp;
        GatewayText.Text = result.Gateway;
        DnsText.Text     = result.DnsServers.Count > 0
            ? string.Join("  ·  ", result.DnsServers.Take(2)) : "—";
    }

    /// <summary>
    /// What the published result's switch has for a way out — <see cref="SwitchUplinkState.NotExternal"/>
    /// for the fallback's NAT switch, which has no uplink to miss and must never be reported as missing
    /// one. Asked per read rather than cached, because it moves when a dock is unplugged and not when the
    /// rules re-evaluate.
    /// </summary>
    private SwitchUplinkState HostUplink(MatchResult result) =>
        HostIdentity.Same(result.SwitchId, _config.Current.Fallback.SwitchId)
            ? SwitchUplinkState.NotExternal
            : _vm.UplinkOf(result.SwitchId);

    // What the host card was last rendered with, so the 2.5 s metrics tick only rewrites those five rows
    // when the verdict actually moved. Without it every tick would re-assign the text and ask WinUI for a
    // layout pass on a card whose content is identical.
    private SwitchUplinkState? _hostUplinkShown;

    // ── Hyper-V services card (issue #114) ──────────────────────────────────────

    private sealed class ServiceRow
    {
        public required HyperVServiceKind Kind;
        public required TextBlock         State;
        public required Button            Action;
    }

    private readonly Dictionary<HyperVServiceKind, ServiceRow> _serviceRows = [];
    // What a row says while this window's own start or stop is in flight, before Windows reports a
    // transition — the stop in particular may first wait on a prompt and on saving VMs.
    private readonly Dictionary<HyperVServiceKind, string> _serviceBusyText = [];

    /// <summary>A service counts as down while stopped or moving, and vmms also when it is missing.
    /// Unknown (not read yet) is not down, so the first second after start-up greys nothing.</summary>
    private bool IsServiceDown(HyperVServiceKind kind) => HyperVServiceNames.IsDown(kind, _services.State(kind));

    private bool VmmsDown       => IsServiceDown(HyperVServiceKind.VirtualMachineManagement);
    private bool AnyServiceDown => HyperVServiceNames.All.Any(IsServiceDown);

    private void BuildServiceRows()
    {
        foreach (var kind in HyperVServiceNames.All)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text              = HyperVServiceNames.DisplayName(kind),
                FontSize          = TitleFontSize,
                FontWeight        = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming      = TextTrimming.CharacterEllipsis,
            };
            // The row shows what the service is used for; the tooltip gives the name Windows' own tools show.
            ToolTipService.SetToolTip(label,
                $"{HyperVServiceNames.WindowsServiceName(kind)} ({HyperVServiceNames.ServiceName(kind)})");

            var state = new TextBlock
            {
                FontSize            = ValueFontSize,
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            Grid.SetColumn(state, 1);

            var button = new Button
            {
                FontSize = 11,
                Padding  = new Thickness(CardButtonPaddingX, 3, CardButtonPaddingX, 3),
                // Wide enough for "Start" and "Stop" alike, so the row does not shift when it flips.
                MinWidth = 52,
            };
            Grid.SetColumn(button, 2);
            button.Click += (_, _) => _ = OnServiceButtonAsync(kind);

            grid.Children.Add(label);
            grid.Children.Add(state);
            grid.Children.Add(button);
            ServicePanel.Children.Add(grid);

            var row = new ServiceRow { Kind = kind, State = state, Action = button };
            _serviceRows[kind] = row;
            UpdateServiceRow(row);
        }
    }

    private void UpdateServiceRows()
    {
        foreach (var row in _serviceRows.Values) UpdateServiceRow(row);
    }

    private void UpdateServiceRow(ServiceRow row)
    {
        var state = _services.State(row.Kind);
        bool busy = _serviceBusyText.TryGetValue(row.Kind, out var busyText);

        // Windows' own transition wins over this window's label: it is the more precise of the two.
        row.State.Text = busy && state is not (HyperVServiceState.Starting or HyperVServiceState.Stopping)
            ? busyText!
            : HyperVServiceNames.StateText(state);
        row.State.Foreground = state switch
        {
            HyperVServiceState.Running => busy ? AppColors.IndicatorOrangeBrush : AppColors.IndicatorGreenBrush,
            HyperVServiceState.Stopped or HyperVServiceState.Starting or HyperVServiceState.Stopping
                                       => AppColors.IndicatorOrangeBrush,
            _                          => AppColors.IndicatorGreyBrush,
        };

        row.Action.Content    = state == HyperVServiceState.Running ? "Stop" : "Start";
        row.Action.Visibility = state is HyperVServiceState.NotInstalled or HyperVServiceState.Unknown
            ? Visibility.Collapsed : Visibility.Visible;
        row.Action.IsEnabled  = !busy && state is HyperVServiceState.Running or HyperVServiceState.Stopped;
        AutomationProperties.SetName(row.Action,
            $"{row.Action.Content} {HyperVServiceNames.DisplayName(row.Kind)}");
    }

    private async Task OnServiceButtonAsync(HyperVServiceKind kind)
    {
        if (_serviceBusyText.ContainsKey(kind)) return;
        var state = _services.State(kind);
        bool stop = state == HyperVServiceState.Running;
        if (!stop && state != HyperVServiceState.Stopped) return;   // mid-transition: the button is disabled anyway

        UiActivityLog.Logger.LogInformation("Dashboard: {Command} service '{Service}'",
            stop ? "Stop" : "Start", HyperVServiceNames.DisplayName(kind));
        _serviceBusyText[kind] = stop ? "Stopping…" : "Starting…";
        UpdateServiceRow(_serviceRows[kind]);
        try
        {
            if (stop) await _serviceActions.StopAsync(kind, VmOpOrigin.Dashboard);
            else      await _serviceActions.StartAsync(kind, VmOpOrigin.Dashboard);
        }
        catch (Exception ex)
        {
            // The flows report their own outcomes; this is only for a fault in the plumbing itself.
            UiActivityLog.Logger.LogWarning(ex, "Dashboard: service {Service} action failed", kind);
            _notify($"{AppInfo.Name} — Hyper-V services",
                    $"{HyperVServiceNames.DisplayName(kind)} could not be "
                  + (stop ? "stopped" : "started")
                  + ". Its state on the dashboard says where it is now, and what went wrong is "
                  + "recorded in the app log.", true);
        }
        finally
        {
            _serviceBusyText.Remove(kind);
            UpdateServiceRow(_serviceRows[kind]);
        }
    }

    /// <summary>
    /// <see cref="HyperVServiceMonitor.StateChanged"/> (background thread). Updates the service rows and
    /// rebuilds the VM cards, whose greying, buttons and whether they may show any value at all follow
    /// the services.
    /// </summary>
    private void OnServiceStateChanged(HyperVServiceKind kind, HyperVServiceState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // A state remembered from before vmms stopped must not come back as the label afterwards.
            if (VmmsDown) _effectiveState.Clear();

            UpdateServiceRows();
            if (BuildCards(_latest))
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (AppWindow.IsVisible) ResizeAndPlace();
                });
        });
    }

    /// <summary>The VM card's Start while a service is down: the services first, then the VM.</summary>
    private async Task StartViaServicesAsync(VmRef vm)
    {
        if (!_startingViaService.Add(vm.Id)) return;
        RefreshCardOverlay(vm.Id);
        try
        {
            await _serviceActions.StartServicesThenVmAsync(vm, VmOpOrigin.Dashboard);
        }
        catch (Exception ex)
        {
            UiActivityLog.Logger.LogWarning(ex, "Dashboard: starting the services for '{Vm}' ({Id}) failed", vm.Shown, vm.Id);
            _notify($"{AppInfo.Name} — {vm.Shown}",
                    "The Hyper-V services could not be started, so the machine was not started either. "
                  + "The services row on the dashboard says where each one is now, and what went wrong "
                  + "is recorded in the app log.", true);
        }
        finally
        {
            _startingViaService.Remove(vm.Id);
            RefreshCardOverlay(vm.Id);
        }
    }

    private void RefreshCardOverlay(string vmId)
    {
        if (!_cards.TryGetValue(vmId, out var card)) return;
        ApplyOverlay(card, ShownStatus(_latest, vmId));
        ApplyRowTooltips(_contentWidth);
    }

    // ── Per-VM cards ────────────────────────────────────────────────────────────

    /// <summary>
    /// Raised by <see cref="VmService"/> (background thread) on the state-change watcher, the
    /// metrics timer, or right after <see cref="VmService.SubscribeMetrics"/>. Replaces the old
    /// 1-second UI-thread poll: cards now update the instant WMI reports something changed.
    /// </summary>
    private void OnVmStatusesChanged(IReadOnlyList<VmStatus> statuses)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _latest = statuses;

            // The host card is otherwise only filled on SwitchApplied, which does not fire when a dock is
            // unplugged from under a switch the rules already agreed on — the uplink verdict arrives with
            // THIS read, so the card has to be offered it here or it keeps reporting a bridge that is gone.
            if (_monitor.LastApplied is { } applied && HostUplink(applied) != _hostUplinkShown)
                ApplyHostStatus(applied);

            bool layoutChanged = BuildCards(statuses);

            // Re-measure when a card's layout changed (rows appeared/disappeared) — or, since issue
            // #57 made width follow content, when a pure VALUE update moved the width requirement: a
            // guest IP arriving, a VM renamed, a rule swapped. Defer by one frame so WinUI's layout
            // pass has processed the new children — otherwise DesiredSize still reflects the previous
            // layout. Comparison is against the BANDED width, so a name growing from 600 to 700 DIP of
            // demand (both past the cap) doesn't churn the window.
            bool widthChanged = Math.Abs(
                DashboardSizing.ContentWidth(DashboardSizing.RequiredContentWidth(SplitRows()), screenLimit: 0)
                - _bandedWidth) > 0.5;

            if (layoutChanged || widthChanged)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (AppWindow.IsVisible) ResizeAndPlace();
                });
            else
                // Same width, same shape — but the TEXT may still have changed, and with it what
                // truncates and what a tooltip must say. Refreshing here (no layout pass, so the
                // per-tick cost the shape check exists to avoid is preserved) is what stops a value
                // silently losing its tooltip, or keeping a stale one naming the previous rule.
                ApplyRowTooltips(_contentWidth);
        });
    }

    /// <summary>
    /// Raised by <see cref="VmService"/> as a power action progresses: an optimistic "Requesting
    /// start…" the instant a button is clicked, then live WMI-job percent, then success (state
    /// watcher takes over) or the exact failure text (e.g. "not enough memory").
    /// </summary>
    private void OnVmOperationProgress(VmOperationProgress progress)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (progress.Phase == VmOpPhase.Succeeded)
            {
                RemoveOp(progress.VmId);
                // Show the achieved state immediately: the real EnabledState can lag several seconds
                // behind a completed op (blank/"Unknown", or still the pre-op state, in the meantime).
                // Hold the achieved state (future HoldUntil) so EffectiveStateName won't let a stale
                // live read overwrite it before the WMI read catches up.
                if (SettledState(progress.Kind) is { } settled)
                    _effectiveState[progress.VmId] = (settled, DateTime.UtcNow.AddSeconds(6));
            }
            else
            {
                _op[progress.VmId]      = progress;
                _opSince[progress.VmId] = DateTime.UtcNow;   // (re)start the overlay's age clock
            }

            // Update just the affected card in place — no need to wait for the next status tick.
            if (_cards.TryGetValue(progress.VmId, out var card))
            {
                ApplyOverlay(card, ShownStatus(_latest, progress.VmId));
                // The overlay rewrites the state label ("Requesting start…" is far wider than
                // "Running"), which shrinks the VM name's slot beside it — so what the header
                // truncates changes here too, and the tooltips must follow (issue #57).
                ApplyRowTooltips(_contentWidth);
            }
        });
    }

    // ── Card cache ──────────────────────────────────────────────────────────────
    // Cards are rebuilt only when their layout shape changes (state category, meter rows,
    // button set); per-tick value changes (CPU %, memory, uptime) are written into the
    // existing TextBlocks/ProgressBars.  This avoids reconstructing ~40 UI objects per VM
    // every second while the dashboard is open.

    private sealed class VmCard
    {
        public required Border      Root;
        public required string      VmId;          // VM ID — keys the IP/op-progress lookups; names may repeat
        public required string      Shape;         // layout signature — rebuild when it changes
        public required TextBlock   Title;         // VM name — Star column of the header row (issue #57: can truncate)
        public required TextBlock   State;
        public required TextBlock   Subtitle;
        public required TextBlock   Ip;            // right-justified IPv4 on the subtitle line
        public required CardButtonRow ButtonsPanel; // power buttons — disabled while an op is in flight
        public TextBlock?   Uptime;
        public TextBlock?   CpuValue;
        public ProgressBar? CpuBar;
        public TextBlock?   MemValue;
        public ProgressBar? MemBar;
        public TextBlock?   DiskValue;
    }

    private readonly Dictionary<string, VmCard> _cards = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _cardOrder = [];

    /// <summary>The "no VMs yet" card (issue #38), or null when real VM cards are showing. Tracked so
    /// the empty state is built once and removed the moment the first VM lands in config.</summary>
    private Border? _emptyState;

    /// <summary>Categorises everything that affects a card's row/button layout. Uses the shared
    /// <see cref="VmStateUi.ClassifyShape"/> so a transitional state gets its own shape (no power
    /// buttons) and rebuilds the card when the transition lands (issue #30, finding 3).</summary>
    private string ShapeOf(VmStatus? s) =>
        VmStateUi.ClassifyShape(s?.State).ToString()
        + "|" + (FormatUptime(s).Length > 0)
        + "|" + (s is { VhdBytes: > 0 })
        // A service going down or coming back changes the card's buttons and greying (issue #114).
        + "|" + VmmsDown + "|" + AnyServiceDown;

    /// <summary>
    /// Creates/updates the VM cards; returns true when any card's layout changed
    /// (so the window needs re-measuring).
    /// </summary>
    private bool BuildCards(IReadOnlyList<VmStatus> statuses)
    {
        // Identified VMs only: an entry an older settings document left unidentified has no ID to key a
        // card on, and Settings is where it is shown as needing attention.
        var vms = _config.Current.VirtualMachines.Where(v => !string.IsNullOrWhiteSpace(v.Id)).ToList();

        // Zero managed VMs → an empty-state card (issue #38). Previously this method simply added no
        // children, leaving the "VIRTUAL MACHINES" header floating over blank space — which reads as a
        // broken window, not as "you haven't set anything up yet", and points at nothing. Note this
        // MUST be handled before the SequenceEqual check below: on a fresh install both `vms` and
        // `_cardOrder` are empty, so that check passes, the loop iterates nothing, and no card would
        // ever be added.
        if (vms.Count == 0)
        {
            if (_emptyState is not null) return false;   // already showing it
            VmPanel.Children.Clear();
            _cards.Clear();
            _cardOrder = [];
            _emptyState = BuildEmptyStateCard();
            VmPanel.Children.Add(_emptyState);
            return true;
        }

        // First VM added (config hot-reload) → drop the empty state and fall through to a real rebuild
        // (_cardOrder is empty, so the wholesale branch below fires).
        if (_emptyState is not null)
        {
            VmPanel.Children.Remove(_emptyState);
            _emptyState = null;
        }

        // VM set/order changed (config edit, first open) → rebuild the panel wholesale.
        if (!vms.Select(v => v.Id).SequenceEqual(_cardOrder, StringComparer.OrdinalIgnoreCase))
        {
            VmPanel.Children.Clear();
            _cards.Clear();
            _cardOrder = vms.Select(v => v.Id).ToList();
            foreach (var vm in vms)
            {
                var card = BuildCard(vm, ShownStatus(statuses, vm.Id));
                _cards[vm.Id] = card;
                VmPanel.Children.Add(card.Root);
            }
            return true;
        }

        bool layoutChanged = false;
        for (int i = 0; i < vms.Count; i++)
        {
            var vm = vms[i];
            var s  = ShownStatus(statuses, vm.Id);
            if (!_cards.TryGetValue(vm.Id, out var card) || card.Shape != ShapeOf(s))
            {
                card = BuildCard(vm, s);          // layout shape changed → rebuild this card
                _cards[vm.Id]        = card;
                VmPanel.Children[i]  = card.Root;
                layoutChanged        = true;
            }
            else
            {
                UpdateCard(card, s);              // same shape → update values in place
            }
        }
        return layoutChanged;
    }

    private static VmStatus? FindStatus(IReadOnlyList<VmStatus> statuses, string vmId) =>
        statuses.FirstOrDefault(x => HostIdentity.Same(x.Id, vmId));

    /// <summary>The status a card may show: none at all while vmms is down, since anything still held
    /// was read before it stopped (issue #114).</summary>
    private VmStatus? ShownStatus(IReadOnlyList<VmStatus> statuses, string vmId) =>
        VmmsDown ? null : FindStatus(statuses, vmId);

    /// <summary>The guest IP a card may show, under the same rule as <see cref="ShownStatus"/>. Also hidden
    /// while the VM's switch has no live connection: any address Hyper-V still reports then belongs to a
    /// network the VM has left.</summary>
    private string ShownIp(string vmId, VmStatus? s) =>
        VmmsDown || s?.SwitchUplinkDown == true ? "" : _vm.GetCachedVmIp(vmId) ?? "";

    /// <summary>
    /// Whether this machine's address belongs to the network its switch leads to. Judged against the
    /// outcome the monitor last applied, which carries both the switch and the network of the adapter
    /// behind it — see <see cref="GuestAddressRules.For"/> for every state that answers
    /// <see cref="GuestAddressFit.Unknown"/> rather than marking a card.
    /// </summary>
    private GuestAddressFit AddressFit(string vmId, VmStatus? s)
    {
        if (VmmsDown || s is null || _monitor.LastApplied is not { } applied) return GuestAddressFit.Unknown;
        return GuestAddressRules.For(
            _vm.GetCachedVmIp(vmId), s.SwitchId, applied.SwitchId, applied.HostCidr, _vm.UplinkOf(s.SwitchId));
    }

    /// <summary>Writes the address column: the address, and before it the one character saying either that
    /// it does not belong to this network or that a new one has been asked for. The words are in the
    /// tooltip, so the row itself stays a switch name and an address.</summary>
    private void ApplyAddress(VmCard card, VmStatus? s)
    {
        var renewing = !VmmsDown && _vm.IsAddressRenewing(card.VmId);
        var fit      = AddressFit(card.VmId, s);
        card.Ip.Text = GuestAddressUi.AddressText(ShownIp(card.VmId, s), fit, renewing);

        var tip = GuestAddressUi.TooltipFor(fit, renewing);
        ToolTipService.SetToolTip(card.Ip, tip.Length > 0 ? tip : null);
    }

    /// <summary>Repaints one machine's address column when its renewal starts or finishes. Raised on a
    /// background thread by <see cref="VmService"/>.</summary>
    private void OnAddressRenewalChanged(string vmId)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_cards.TryGetValue(vmId, out var card))
                ApplyAddress(card, ShownStatus(_latest, card.VmId));
        });
    }

    private void UpdateCard(VmCard card, VmStatus? s)
    {
        ApplyOverlay(card, s);
        ApplySubtitle(card.Subtitle, card.VmId, s);
        ApplyAddress(card, s);
        if (card.Uptime is not null) card.Uptime.Text = FormatUptime(s);
        if (s is null) return;
        if (card.CpuValue is not null) { card.CpuValue.Text = $"{s.Cpu}%"; SetBar(card.CpuBar, s.Cpu / 100.0); }
        if (card.MemValue is not null) { card.MemValue.Text = $"{s.MemAssignedMb:N0} MB"; SetBar(card.MemBar, s.MemoryFraction); }
        if (card.DiskValue is not null) card.DiskValue.Text = $"{s.VhdGb:N1} GB";
    }

    // ── Live power-op overlay ────────────────────────────────────────────────────
    // A VM power action doesn't wait for a WMI round-trip before the UI reacts: BeginPowerAction
    // raises an optimistic "Requesting start…" synchronously, then live job percent, then success
    // (the state watcher takes over) or the exact failure text. This overlays that message onto the
    // state label and disables the card's buttons while the operation is in flight, applied both
    // per-tick (UpdateCard) and the instant a progress event arrives (OnVmOperationProgress).

    private void ApplyOverlay(VmCard card, VmStatus? s)
    {
        // An overlay can outlive its operation and needs the real, state-watcher-driven status to
        // retire it once the VM reaches the operation's target state:
        //   • a "Failed" that was really a false "timed out" (TrackJob's poll deadline elapsed while a
        //     slow job was still running), which nothing else clears; and
        //   • a graceful Shutdown, which only ever emits a "Shutting down…" Running phase (the guest
        //     powers off asynchronously) and so never gets a Succeeded to clear it.
        // Succeeded ops are already removed in OnVmOperationProgress, so this covers the stuck cases.
        if (_op.TryGetValue(card.VmId, out var staleOp) && ReachedTarget(staleOp.Kind, s))
            RemoveOp(card.VmId);

        // Age-out overlays that never clear on their own: any operation stuck in the Running phase, such
        // as a hung or cancelled graceful Shutdown (finding 1). Runs on every ~2.5 s metrics tick while
        // the dashboard is open, so a stuck card re-enables itself.
        if (_op.TryGetValue(card.VmId, out var timedOp) &&
            _opSince.TryGetValue(card.VmId, out var since) &&
            VmStateUi.IsOverlayExpired(timedOp.Kind, timedOp.Phase, DateTime.UtcNow - since))
            RemoveOp(card.VmId);

        if (_op.TryGetValue(card.VmId, out var op) && op.Message is { Length: > 0 } msg)
        {
            // A failure stays until it is cleared, so it carries the mark that says it can be, and its
            // tooltip carries both the sentence behind the short line and how to clear it. Progress
            // messages keep the old behaviour: hover text only where the line had to be cut.
            bool failed = op.Phase == VmOpPhase.Failed;
            var line    = Truncate(msg, failed ? VmFailureText.CardLimit : 30);

            card.State.Text       = failed ? $"{line} {VmFailureText.DismissMark}" : line;
            card.State.Foreground = failed ? AppColors.IndicatorRedBrush : AppColors.IndicatorOrangeBrush;

            var detail = string.IsNullOrWhiteSpace(op.Detail) ? msg : op.Detail!.Trim();
            ToolTipService.SetToolTip(card.State,
                failed                 ? $"{detail} {VmFailureText.DismissHint}"
              : msg.Length > 30        ? msg
              :                          null);
        }
        else if (_startingViaService.Contains(card.VmId))
        {
            card.State.Text       = "Starting service…";
            card.State.Foreground = AppColors.IndicatorOrangeBrush;
            ToolTipService.SetToolTip(card.State, null);
        }
        else if (VmmsDown)
        {
            // Nothing can be known about the VM while vmms is down; saying so beats a remembered state.
            card.State.Text       = "Service stopped";
            card.State.Foreground = AppColors.IndicatorGreyBrush;
            ToolTipService.SetToolTip(card.State,
                $"{HyperVServiceNames.DisplayName(HyperVServiceKind.VirtualMachineManagement)} is not running. "
                + "Start starts it, then the VM.");
        }
        else
        {
            var state = EffectiveStateName(card.VmId, s);
            // The VM's active Msvm_ConcreteJob carries a finer-grained verb+percent than the coarse
            // EnabledState-derived state — e.g. "Restoring (10%)" for a resume-from-Saved that reports
            // the same EnabledState ("Starting") as a cold boot (issue #13). This mirrors Hyper-V
            // Manager's Status column and covers operations started externally in MMC, not just
            // app-initiated ones. Prefer it for the displayed text when present, but keep colouring on
            // the coarse `state` — BrushForState only recognises a small fixed set of names
            // ("Running"/"Paused"/"Saved"), and an unrecognised verb like "Restoring" would otherwise
            // fall through to the grey catch-all instead of "Starting"'s usual colour.
            card.State.Text       = s is { JobStatus: { Length: > 0 } job } ? job : state;
            card.State.Foreground = BrushForState(state);
            ToolTipService.SetToolTip(card.State, null);   // clear any tooltip left by a prior overlay message
        }

        SetButtonsEnabled(card, !IsOpActive(card.VmId) && !_startingViaService.Contains(card.VmId));
    }

    /// <summary>
    /// The state string to show for a VM — never empty and never the bare "Unknown" sentinel MapState
    /// emits for an unpopulated/unmapped EnabledState. A recognised state is remembered as the
    /// last-known-good; when the live read is null or "Unknown" (the post-operation settling window,
    /// where MMC's own State/Status columns also go blank) the remembered value is shown instead, or
    /// "Updating" if we've never yet seen a good state for this VM.
    /// </summary>
    private string EffectiveStateName(string vmName, VmStatus? s)
    {
        var live = s?.State is { Length: > 0 } st && !st.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? st : null;
        bool remembered = _effectiveState.TryGetValue(vmName, out var entry);

        // A just-succeeded op holds its achieved state (HoldUntil in the future): keep showing it so a
        // stale pre-op read can't flip the label back — until the live read confirms it (they agree) or
        // the grace lapses.
        if (remembered && entry.HoldUntil > DateTime.UtcNow
            && !string.Equals(live, entry.Name, StringComparison.OrdinalIgnoreCase))
            return entry.Name;

        // Otherwise a recognised live read wins and becomes the fallback (past HoldUntil); an
        // unrecognised one ("Unknown"/blank in the post-op settling window) falls back to what we last
        // named, or "Updating" if we've never seen a good state for this VM.
        if (live is not null)
        {
            _effectiveState[vmName] = (live, DateTime.MinValue);
            return live;
        }
        return remembered ? entry.Name : "Updating";
    }

    private static Brush BrushForState(string state) =>
        state.Equals("Running", StringComparison.OrdinalIgnoreCase) ? AppColors.IndicatorGreenBrush
      : state.Equals("Paused",  StringComparison.OrdinalIgnoreCase)
        || state.Equals("Saved", StringComparison.OrdinalIgnoreCase) ? AppColors.IndicatorOrangeBrush
      :                                                                 AppColors.IndicatorGreyBrush;

    private static string? SettledState(VmOpKind kind) => VmStateUi.SettledState(kind);

    private static bool ReachedTarget(VmOpKind kind, VmStatus? s) => VmStateUi.ReachedTarget(kind, s);

    private bool IsOpActive(string vmName) =>
        _op.TryGetValue(vmName, out var op) && op.Phase is VmOpPhase.Requested or VmOpPhase.Running;

    /// <summary>Removes a VM's overlay op and its age timestamp together, keeping the two dictionaries in sync.</summary>
    private void RemoveOp(string vmName)
    {
        _op.Remove(vmName);
        _opSince.Remove(vmName);
    }

    /// <summary>
    /// Clears a machine's failure when its mark is selected. A failure no longer ages off the card — a
    /// start that fails a minute after it was asked for would otherwise arrive on a card that had
    /// already forgotten the operation — so this, or the machine reaching the state the operation was
    /// after, is what retires it. Returns whether there was a failure to clear, so a tap on a card
    /// showing anything else falls through untouched.
    /// </summary>
    private bool DismissFailure(string vmId)
    {
        if (!_op.TryGetValue(vmId, out var op) || op.Phase != VmOpPhase.Failed) return false;
        RemoveOp(vmId);
        if (_cards.TryGetValue(vmId, out var card))
        {
            ApplyOverlay(card, ShownStatus(_latest, vmId));
            ApplyRowTooltips(_contentWidth);
        }
        return true;
    }

    // Control, not Button: Connect is a SplitButton, which is not a Button, and a row left half-live
    // during an operation would still open the connection settings.
    private static void SetButtonsEnabled(VmCard card, bool enabled)
    {
        foreach (var child in card.ButtonsPanel.Children)
            if (child is Control c) c.IsEnabled = enabled;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static void SetBar(ProgressBar? bar, double fraction)
    {
        if (bar is null) return;
        bar.Value      = Math.Clamp(fraction * 100, 0, 100);
        bar.Foreground = BarBrush(fraction);
    }

    private static Brush BarBrush(double fraction) =>
        fraction <= 0.5  ? AppColors.GaugeLowBrush
      : fraction <= 0.85 ? AppColors.GaugeMedBrush
      :                    AppColors.GaugeHighBrush;

    /// <summary>
    /// The VM sub-row's "switch · rule" line.
    ///
    /// <para>The separator is <c>" · "</c>, not the <c>"  ·  "</c> it was before issue #57: two spaces
    /// each side spent 5 characters — ~29 DIP at this row's 10 px in the brand mono face, where EVERY
    /// character costs the same 0.586 em — on a row that was truncating its rule name. Espen asked for
    /// the empty space between the mode and the rule name to come back; this string IS that space, and
    /// reclaiming it is free, whereas widening the window spends screen. One space each side still
    /// separates the two values plainly. (The HOST NETWORK card's 62 DIP label column was the other
    /// candidate — see <see cref="DashboardSizing.CardChromeWidth"/>'s siblings in the XAML — but its
    /// ~17 DIP beyond "Gateway" is the gutter BETWEEN a label and its value, not between the mode and
    /// the rule name, and it is a legible gutter rather than waste.)</para>
    ///
    /// <para>The rule name appears only on a VM that rule applies to: a manual override names one VM,
    /// and the others are not on it. A switch whose connection to the outside is gone says so.</para>
    /// </summary>
    private string Subtitle(string vmId, VmStatus? s)
    {
        var switchText = !string.IsNullOrWhiteSpace(s?.Switch) ? s!.Switch : "—";
        // The same words the host card and the tray tooltip use — one phrase, held in NetworkStatusUi.
        if (s?.SwitchUplinkDown == true) switchText += NetworkStatusUi.NoConnectionOutSuffix;
        var applied = _monitor.LastApplied;
        return applied is not null && applied.TargetVms.Any(v => HostIdentity.Same(v.Id, vmId))
            ? $"{switchText} · {applied.RuleName}"
            : switchText;
    }

    /// <summary>Sets a card's sub-row text, red while its switch has no live connection.</summary>
    private void ApplySubtitle(TextBlock subtitle, string vmId, VmStatus? s)
    {
        subtitle.Text = Subtitle(vmId, s);
        subtitle.Foreground = s?.SwitchUplinkDown == true
            ? AppColors.IndicatorRedBrush
            : (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
    }

    /// <summary>
    /// The zero-VMs card (issue #38). Same Border idiom as a real VM card so the section still reads as
    /// a populated list rather than a rendering failure, and it names the next action that matters.
    ///
    /// <para>The copy is <see cref="VmConfigUi.NoManagedVmsMessage"/> — not a literal here — because the
    /// comment that used to sit in its place claimed the card deliberately avoided naming a menu path
    /// while the literal underneath named one ("use Manage VMs"), and nothing could notice the
    /// contradiction. It lives with the rest of the managed-VMs copy now, with the reasoning attached to
    /// the string itself and a test on it.</para>
    /// </summary>
    private static Border BuildEmptyStateCard() => new()
    {
        CornerRadius    = new CornerRadius(6),
        Padding         = new Thickness(10, 8, 10, 8),
        Background      = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
        BorderBrush     = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        BorderThickness = new Thickness(1),
        Child = new TextBlock
        {
            Text         = VmConfigUi.NoManagedVmsMessage,
            FontSize     = 12,
            TextWrapping = TextWrapping.Wrap,
            Opacity      = 0.75,
        },
    };

    private VmCard BuildCard(VmTarget vm, VmStatus? s)
    {
        bool running = s?.IsRunning == true;
        var rows = new StackPanel { Spacing = 6 };

        // ── Header: VM name + state (+ uptime when running) ─────────────────
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            // The name the host reports now, else the one last seen: shown only, never looked up.
            Text              = string.IsNullOrWhiteSpace(s?.Name) ? vm.Name : s.Name,
            FontSize          = TitleFontSize,
            FontWeight        = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            // Trim rather than clip (issue #57). ApplyRowSizing gives this row a tooltip whenever the
            // name cannot fit; the ellipsis is what makes an unforeseen trim (a name in a script the
            // brand mono face lacks, which DashboardSizing under-measures) legible rather than silent.
            TextTrimming      = TextTrimming.CharacterEllipsis,
        };
        Grid.SetRowSpan(title, 2);
        // Text/Foreground set below via ApplyOverlay once the VmCard exists (single source of
        // truth for the state label, shared with UpdateCard and OnVmOperationProgress).
        var stateLabel = new TextBlock
        {
            FontSize             = 12,   // matches the dashboard's unified right-column value size
            VerticalAlignment    = VerticalAlignment.Center,
            HorizontalAlignment  = HorizontalAlignment.Right,
        };
        // Selecting the label clears a failure showing on it; every other state ignores the tap.
        var stateVmId = vm.Id;
        stateLabel.Tapped += (_, e) => e.Handled = DismissFailure(stateVmId);
        Grid.SetColumn(stateLabel, 1);
        Grid.SetRow(stateLabel, 0);
        header.Children.Add(title);
        header.Children.Add(stateLabel);

        TextBlock? uptimeLbl = null;
        var uptimeText = FormatUptime(s);
        if (!string.IsNullOrEmpty(uptimeText))
        {
            uptimeLbl = new TextBlock
            {
                Text                = uptimeText,
                FontSize            = 12,   // matches the dashboard's unified right-column value size
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground          = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            };
            Grid.SetColumn(uptimeLbl, 1);
            Grid.SetRow(uptimeLbl, 1);
            header.Children.Add(uptimeLbl);
        }

        rows.Children.Add(header);

        // ── Switch / rule subtitle (left) + guest IPv4 (right, stands alone) ──
        var tertiary = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
        var subRow = new Grid();
        subRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        subRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var subtitle = new TextBlock
        {
            Text              = Subtitle(vm.Id, s),
            FontSize          = SubtitleFontSize,
            Foreground        = s?.SwitchUplinkDown == true ? AppColors.IndicatorRedBrush : tertiary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming      = TextTrimming.CharacterEllipsis,   // see `title` above (issue #57)
        };
        Grid.SetColumn(subtitle, 0);

        // IP comes from VmService's cache (WMI, refreshed by the metrics loop/tooltip path) — no extra poll.
        var ipLabel = new TextBlock
        {
            Text                = ShownIp(vm.Id, s),
            FontSize            = ValueFontSize,   // matches the dashboard's unified right-column value size
            Foreground          = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment   = VerticalAlignment.Center,
            // This margin IS the sub-row's gap — DashboardSizing is handed the same constant rather
            // than a second copy of the number, so the arithmetic cannot drift from the layout.
            Margin              = new Thickness(SubRowGap, 0, 0, 0),
        };
        Grid.SetColumn(ipLabel, 1);

        subRow.Children.Add(subtitle);
        subRow.Children.Add(ipLabel);
        rows.Children.Add(subRow);

        // ── Metrics (running VMs only) ───────────────────────────────────────
        (TextBlock Value, ProgressBar? Bar)? cpu = null, mem = null, disk = null;
        if (running && s is not null)
        {
            cpu = AddMeter(rows, "CPU", $"{s.Cpu}%",                s.Cpu / 100.0);
            mem = AddMeter(rows, "Mem", $"{s.MemAssignedMb:N0} MB", s.MemoryFraction);
        }
        // "VHD", not "Disk" (issue #42): the value is the summed size of the VM's VHD FILES on the
        // host (VmService.RefreshVhd → FileInfo.Length), not the guest's disk usage or free space.
        // Labelled "Disk" beside CPU/Mem it read as a guest metric, which it is not.
        if (s is not null && s.VhdBytes > 0)
            disk = AddMeter(rows, "VHD", $"{s.VhdGb:N1} GB", -1);

        // ── Power buttons ────────────────────────────────────────────────────
        var buttonsPanel = BuildButtons(vm, s);
        rows.Children.Add(buttonsPanel);

        // Greyed while a service is down (issue #114). The buttons stay at full strength: Start is the
        // one thing on the card that still works, and it brings the service up first.
        if (AnyServiceDown)
            foreach (var child in rows.Children)
                if (!ReferenceEquals(child, buttonsPanel)) child.Opacity = 0.5;

        var root = new Border
        {
            CornerRadius  = new CornerRadius(6),
            Padding       = new Thickness(10, 8, 10, 8),
            Background    = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush   = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Child         = rows,
        };

        var card = new VmCard
        {
            Root         = root,
            VmId         = vm.Id,
            Shape        = ShapeOf(s),
            Title        = title,
            State        = stateLabel,
            Subtitle     = subtitle,
            Ip           = ipLabel,
            ButtonsPanel = buttonsPanel,
            Uptime       = uptimeLbl,
            CpuValue     = cpu?.Value,  CpuBar = cpu?.Bar,
            MemValue     = mem?.Value,  MemBar = mem?.Bar,
            DiskValue    = disk?.Value,
        };
        ApplyOverlay(card, s);
        ApplyAddress(card, s);   // the mark and its tooltip, which the initial Text above cannot carry
        return card;
    }

    // Adds a "label + optional progress bar + value" row and returns the mutable parts
    // so UpdateCard can refresh them in place on later ticks.
    private static (TextBlock Value, ProgressBar? Bar) AddMeter(
        StackPanel rows, string label, string value, double fraction)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text              = label,
            FontSize          = 11,   // matches the dashboard's larger grey left-column label size
            FontWeight        = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground        = AppColors.IndicatorGreyBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(lbl, 0);
        g.Children.Add(lbl);

        ProgressBar? bar = null;
        if (fraction >= 0)
        {
            bar = new ProgressBar
            {
                Minimum           = 0,
                Maximum           = 100,
                Value             = Math.Clamp(fraction * 100, 0, 100),
                Height            = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground        = BarBrush(fraction),
            };
            Grid.SetColumn(bar, 1);
            g.Children.Add(bar);
        }

        var val = new TextBlock { Text = value, FontSize = 12, Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"], VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(val, 2);
        g.Children.Add(val);

        rows.Children.Add(g);
        return (val, bar);
    }

    /// <summary>
    /// Horizontal padding of a card's action buttons, and the arithmetic the row's width turns on. This
    /// non-wrapping row is the one place the dashboard's width floor genuinely binds, so the padding is
    /// 6 rather than the stock 11: at 11 px these captions are already small, and shrinking the text is a
    /// worse trade than shaving padding.
    ///
    /// The worst case is a Running VM — "Shut down" + "Pause" + "Save" + "Connect", where Connect is a
    /// split button:
    ///
    ///   available at a 340 content width - Root padding (20+20) - card padding (10+10) - card border (1+1) = 278 DIP
    ///   captions at 11 px Cascadia Code (0.586 em/char, measured from the shipped .ttf) = 161.1
    ///   three plain buttons = (6 + 6 padding + 1 + 1 border) × 3 = 42;  spacing = 6 × 3 gaps = 18
    ///   Connect's chevron half = a fixed 35 DIP column plus a 1 DIP separator, and no primary border
    ///   total = 269.1 DIP  → ~9 DIP of slack
    ///
    /// The chevron is what sets <see cref="DashboardSizing.MinContentWidth"/>: it costs ~34 DIP more than
    /// the same caption as a Button, which the previous 320 floor had no room for. WinUI's own SplitButton
    /// template sizes that column from <c>SplitButtonSecondaryButtonSize</c>, declared 35 DIP beside the
    /// control and 32 in the framework's older dictionary — the row fits at either.
    ///
    /// A row that still cannot fit keeps every caption at its natural width and overflows rather than
    /// cutting one (<see cref="CardButtonRow"/>).
    /// </summary>
    private const double CardButtonPaddingX = 6;

    /// <summary>Gap between adjacent buttons on a card's action row, in DIP.</summary>
    private const double CardButtonSpacing = 6;

    private CardButtonRow BuildButtons(VmTarget vm, VmStatus? s)
    {
        var panel = new CardButtonRow { Spacing = CardButtonSpacing, Margin = new Thickness(0, 2, 0, 0) };

        // Power actions are synchronous, non-blocking fire-and-forget calls: BeginPowerAction
        // raises the optimistic "Requesting …" overlay before returning, then reports live
        // progress/failure via VmService.OperationProgress. No await, no reload — the card updates
        // itself from that event and from the state watcher.
        void PowerBtn(string text, VmOpKind kind)
        {
            var button = new Button
            {
                Content             = text,
                FontSize            = 11,
                Padding             = new Thickness(CardButtonPaddingX, 3, CardButtonPaddingX, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Command  = new RelayCommand(() =>
                {
                    UiActivityLog.Logger.LogInformation("Dashboard: {Command} '{Vm}' ({Id})", text, vm.Name, vm.Id);
                    _vm.BeginPowerAction(vm.Ref, kind, VmOpOrigin.Dashboard);
                }),
            };
            ToolTipService.SetToolTip(button, PowerVerbHint(kind));
            panel.Children.Add(button);
        }

        // The actions that bring a service or a machine up before opening a console need an awaited Task.
        void TaskBtn(string text, string hint, Func<Task> action)
        {
            var button = new Button
            {
                Content             = text,
                FontSize            = 11,
                Padding             = new Thickness(CardButtonPaddingX, 3, CardButtonPaddingX, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Command  = new RelayCommand(() =>
                {
                    UiActivityLog.Logger.LogInformation("Dashboard: {Command} '{Vm}' ({Id})", text, vm.Name, vm.Id);
                    _ = action();
                }),
            };
            ToolTipService.SetToolTip(button, hint);
            panel.Children.Add(button);
        }

        // Connect carries a second action, so it is a SplitButton: the main half opens the console exactly
        // as the plain button did, and the chevron offers Hyper-V's own connection settings dialog for the
        // same machine. Built the way the Settings window builds its drop-downs — a MenuFlyout of
        // MenuFlyoutItems, each with a RelayCommand. Both alignments are set because the stock SplitButton
        // style pins itself Left and Center, which would leave it short of the share the row gives it.
        void ConnectSplitBtn()
        {
            var connect = new SplitButton
            {
                Content             = "Connect",
                FontSize            = 11,
                Padding             = new Thickness(CardButtonPaddingX, 3, CardButtonPaddingX, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment   = VerticalAlignment.Stretch,
                Command             = new RelayCommand(() =>
                {
                    UiActivityLog.Logger.LogInformation("Dashboard: Connect '{Vm}' ({Id})", vm.Name, vm.Id);
                    _ = ConnectAsync(vm);
                }),
            };

            var menu = new MenuFlyout();
            menu.Items.Add(new MenuFlyoutItem
            {
                Text    = "Connection settings…",
                Command = new RelayCommand(() =>
                {
                    UiActivityLog.Logger.LogInformation("Dashboard: Connection settings '{Vm}' ({Id})", vm.Name, vm.Id);
                    Shell.OpenVmConnect(vm.Id, settingsOnly: true, vmName: vm.Name);
                }),
            });
            connect.Flyout = menu;

            // The two halves are template buttons, so each takes its own hover text once the template is
            // built. Should a template ever lack them, the whole control carries both texts instead.
            connect.Loaded += (_, _) =>
            {
                var main    = FindTemplateButton(connect, "PrimaryButton");
                var chevron = FindTemplateButton(connect, "SecondaryButton");
                if (main is null || chevron is null)
                {
                    ToolTipService.SetToolTip(connect, $"{ConnectHint} Arrow: {ConnectChevronHint}");
                    return;
                }
                ToolTipService.SetToolTip(main, ConnectHint);
                ToolTipService.SetToolTip(chevron, ConnectChevronHint);
            };

            panel.Children.Add(connect);
        }

        // A service is down (issue #114): the one offer is Start, which brings the services up and then
        // the VM. With vmms down the VM's state is unknown, so Start is always offered; with only the
        // Host Compute Service down the state is real, and Start is offered where a start makes sense.
        if (AnyServiceDown)
        {
            var shape = VmStateUi.ClassifyShape(s?.State);
            if (VmmsDown || shape is VmStateUi.Shape.Off or VmStateUi.Shape.Saved or VmStateUi.Shape.Paused)
                TaskBtn("Start", "Starts the stopped Hyper-V services first, then the machine.",
                        () => StartViaServicesAsync(vm.Ref));
            return panel;
        }

        // Buttons are driven off the shared VmStateUi verb model (cleanup 9) so the dashboard, the tray
        // VM-power menu and the state classifier can't drift: the power verbs come from AllowedVerbs,
        // "Connect" from CanConnect, and "Start & Connect" is offered exactly when Start is (an Off/Saved
        // VM). A transitional (Saving/Stopping/…) or as-yet-unknown state yields no verbs — offering any
        // mid-transition would just return 0x8007 — and the state watcher rebuilds the card the instant
        // the transition lands (finding 3).
        var allowed = VmStateUi.AllowedVerbs(s?.State);
        foreach (var kind in allowed)
            PowerBtn(PowerVerbLabel(kind), kind);
        if (allowed.Contains(VmOpKind.Start))
            TaskBtn("Start & Connect", StartAndConnectHint, () => StartAndConnectAsync(vm));
        if (VmStateUi.CanConnect(s?.State))
            ConnectSplitBtn();
        return panel;
    }

    /// <summary>Hover text for a power verb: what the request does to the machine. Start and Resume send
    /// the same request, so each text is about the state the button is offered in.</summary>
    private static string PowerVerbHint(VmOpKind kind) => kind switch
    {
        VmOpKind.Start    => "Boots a machine that is off, or restores a saved one from its saved state.",
        VmOpKind.Shutdown => "Asks the guest operating system to shut down normally.",
        VmOpKind.Pause    => "Freezes the machine in host memory; nothing is saved to disk.",
        VmOpKind.Save     => "Writes the machine's state to disk and stops it.",
        VmOpKind.Resume   => "Continues the paused machine from where it froze.",
        _                 => kind.ToString(),
    };

    private static string StartAndConnectHint =>
        $"Starts the machine, then opens its console as Connect does, once it is running or {StartAndConnectTimeout.TotalSeconds:0} s have passed.";

    private const string ConnectHint =
        "Opens the machine's console, first putting its network adapter on the virtual switch the network rules last chose.";

    private const string ConnectChevronHint =
        "Opens a menu with Connection settings (display size, saved credentials, local resources).";

    /// <summary>The template button called <paramref name="name"/> inside <paramref name="root"/>, or null.</summary>
    private static Button? FindTemplateButton(DependencyObject root, string name)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b && b.Name == name) return b;
            if (FindTemplateButton(child, name) is { } found) return found;
        }
        return null;
    }

    /// <summary>Button caption for a power verb on the dashboard card (the tray menu uses "&amp;&amp;"-escaped
    /// captions for its composite items, so the label lives at each call site rather than in VmStateUi).</summary>
    private static string PowerVerbLabel(VmOpKind kind) => kind switch
    {
        VmOpKind.Start    => "Start",
        // "Shut down", not "Shutdown": it is the verb the user invokes, and the Settings bridge-lost
        // picker has always said "Shut down" (SettingsOptions.BridgeLostActions) — the app disagreed
        // with itself about its own vocabulary (issue #42).
        VmOpKind.Shutdown => "Shut down",
        VmOpKind.Pause    => "Pause",
        VmOpKind.Save     => "Save",
        VmOpKind.Resume   => "Resume",
        _                 => kind.ToString(),
    };

    /// <summary>
    /// "Connect" and the tail of "Start &amp; Connect": put the VM on the applied virtual switch, then open
    /// its console. BOTH card buttons reach this — the standalone "Connect", and "Start &amp; Connect" via
    /// <see cref="StartAndConnectAsync"/> — so both are covered by one fix, which is why issue #45 is
    /// fixed here rather than at the two buttons.
    ///
    /// <para>The decision logic lives in <see cref="VmConnectFlow"/> — including the deliberate rule that
    /// a failed bind is REPORTED but still connects — so it can be tested without a WinUI or Hyper-V
    /// host. This method is only wiring, and is meant to stay that way: the bug it fixes (issue #45) was
    /// precisely a <c>bool</c> quietly discarded in four lines of code-behind that nothing could test.</para>
    /// </summary>
    /// <summary>Puts the machine on the switch the rules settled on, and — when that actually moved it —
    /// asks it for an address of that network on the way. The flow above only needs to know whether the
    /// machine is now on the switch; the monitor owns the rule about when a link may be cycled.</summary>
    private async Task<bool> MoveForConnectAsync(VmTarget vm, SwitchRef sw)
    {
        var outcome = await _hyperV.ApplySwitchAsync(vm.Ref, vm.NicId, sw);
        _monitor.RenewAddressAfterMove(vm, outcome);
        return outcome != SwitchMoveOutcome.Failed;
    }

    private async Task ConnectAsync(VmTarget vm)
    {
        // Read ONCE and use that value everywhere below, including the log. _monitor.LastApplied is a
        // plain non-volatile field written by NetworkMonitor's own thread, so re-reading it after the
        // await could return a different result than the one this connect bound against — and the log
        // line would then name a different switch than the balloon the user just read, in the very file
        // that balloon tells them to consult.
        var applied       = _monitor.LastApplied;
        var appliedSwitch = applied is null ? null : new SwitchRef(applied.SwitchId, applied.SwitchName);

        var result = await VmConnectFlow.RunAsync(
            vm.Ref.Shown,
            appliedSwitch,
            sw     => MoveForConnectAsync(vm, sw),
            // Same channel and same reasoning as the tray's manual network actions (App.InitTrayIcon):
            // a balloon, NOT suppressed by a visible dashboard. The dashboard is by definition visible
            // here — the user just clicked a button on it — so the default suppression would swallow
            // this report entirely, which is the failure mode issue #37's FailureAnnouncer rule 2 was
            // written about. A modal dialog was the alternative and is worse: it would block the console
            // the user asked for behind an OK button.
            //
            // The Task.Yield is what makes VmConnectFlow's ordering rule real rather than aspirational.
            // _notify reaches App.ShowBalloon, whose whole body is _ui.TryEnqueue(...) — it QUEUES the
            // balloon at Normal priority and returns, so without this the balloon would still be sitting
            // in the queue while Process.Start put vmconnect in the foreground. Yielding posts this
            // continuation through the same DispatcherQueue at the same priority, which is FIFO, so
            // resuming here means the balloon's callback has already run.
            async message =>
            {
                _notify($"{AppInfo.Name} — {vm.Name}", message, true);
                await Task.Yield();
            },
            ()      => Shell.OpenVmConnect(vm.Id));

        if (result.Error is not null)
            UiActivityLog.Logger.LogWarning(result.Error, "Connect: switch bind threw for '{Vm}'", vm.Name);
        else if (result.Bind == VmConnectFlow.BindStep.Failed)
            UiActivityLog.Logger.LogWarning("Connect: could not confirm '{Vm}' on switch '{Switch}'; connecting anyway",
                                            vm.Name, appliedSwitch?.Shown);
    }

    private async Task StartAndConnectAsync(VmTarget vm)
    {
        // BeginPowerAction is fire-and-forget (see PowerBtn); WaitUntilRunningAsync replaces the old
        // flat 2.5s guess with an actual readiness wait (event-driven off VmService.StatusesChanged —
        // see its doc comment). On timeout it proceeds anyway rather than hanging the button — vmconnect
        // itself tolerates attaching to a VM that's still finishing boot.
        // Keeps Hyper-V's reason for a failed start, so giving up can say why. Subscribed before the
        // start is requested, so a failure that arrives at once is not missed.
        string? failure = null;
        void OnProgress(VmOperationProgress p)
        {
            if (p.Phase == VmOpPhase.Failed && p.Kind == VmOpKind.Start && HostIdentity.Same(p.VmId, vm.Id))
                failure = p.Detail ?? p.Message;
        }

        VmService.StartReadiness readiness;
        _vm.OperationProgress += OnProgress;
        try
        {
            _vm.BeginPowerAction(vm.Ref, VmOpKind.Start, VmOpOrigin.Dashboard);
            readiness = await _vm.WaitUntilRunningAsync(vm.Id, StartAndConnectTimeout);
        }
        finally
        {
            _vm.OperationProgress -= OnProgress;
        }

        // Don't launch vmconnect onto a VM that failed to start (issue #30, finding 6); a plain timeout
        // still connects, since vmconnect tolerates attaching to a VM that's still finishing boot.
        if (readiness == VmService.StartReadiness.Failed)
        {
            // The command reports its own outcome, and the visible dashboard must not suppress it (#69).
            UiActivityLog.Logger.LogWarning("Start & Connect: '{Vm}' did not start, so its console was not opened", vm.Name);
            _notify($"{AppInfo.Name} — {vm.Name}", VmPowerUi.StartAndConnectAbandonedMessage(vm.Name, failure), true);
            return;
        }
        await ConnectAsync(vm);
    }

    /// <summary>
    /// Formats the VM uptime for display on the card header.
    /// Returns empty string when the VM is not running or the uptime string is unavailable.
    /// Examples: "47m", "3h 14m", "1d 3h".
    /// </summary>
    private static string FormatUptime(VmStatus? s) => UptimeFormatter.Format(s);
}
