// SPDX-License-Identifier: AGPL-3.0-only
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using HaCompanion.App.Controls;
using global::Windows.ApplicationModel.DataTransfer;
using HaCompanion.App.Services;
using HaCompanion.Core.Configuration;
using HaCompanion.Core.Models;
using HaCompanion.Core.Web;
using HaCompanion.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using WinRT.Interop;

namespace HaCompanion.App.Windows;

/// <summary>
/// The Win+Ctrl+H quick panel: a borderless, always-on-top overlay pinned to the
/// right edge of the work area by default, or — per QuickPanelDock — the left, top or bottom
/// edge, positioned along that edge by QuickPanelAlign (geometry: <see cref="QuickPanelLayout"/>).
/// Width and height can be dragged live and are remembered. The panel slides in/out as one unit (like the Win11
/// notification centre) by moving the whole window — plain per-tick moves at constant
/// size, the only slide mechanism that stays butter-smooth with an embedded WebView
/// (region- and width-based variants both stalled the UI thread; see <see cref="MovePx"/>).
/// Dismisses on focus loss or Esc, and hosts the editable pinned-tile layout.
/// </summary>
/// <remarks>
/// Animation model: a single desired-state field (<see cref="_isOpen"/>) is the sole
/// source of truth. Every show/hide request just sets that target and (re)starts a slide
/// from the window's CURRENT position toward the target edge; the timer runs on pure
/// elapsed time and only stops at the target, so the panel always converges to its last
/// requested state no matter how fast the hotkey is spammed. Reentrancy (Show()/Activate()
/// pump the message loop, so a queued WM_HOTKEY can call back mid-setup) is contained by
/// <see cref="_inSetup"/>: nested calls only flip the target; the outer frame runs one slide.
///
/// Geometry is always taken from the primary display, using that monitor's
/// own effective DPI, and the window is positioned with absolute-pixel <c>SetWindowPos</c>
/// calls. This is deliberate: <c>AppWindow.Move</c> reinterprets its coordinates when the
/// window crosses a per-monitor-DPI boundary, which on a multi-monitor rig let each rapid
/// open/close walk the window onto the neighbouring display until it parked half-off. Fixing
/// the target monitor per open (never from the window's own drifted position) and moving in
/// raw screen pixels removes that feedback loop.
/// </remarks>
public sealed partial class QuickPanelWindow : Window
{
    private const int DefaultPanelWidthDip = 400;
    private const int AnimDurationMs = 200;

    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    public QuickPanelViewModel ViewModel { get; }

    private readonly IntPtr _hwnd;
    private readonly ISettingsStore _settingsStore;
    private readonly DispatcherQueueTimer _animTimer;
    private readonly DispatcherQueueTimer _previewTimer;
    private Task? _webInitTask;
    private int _webResetGen; // bumped by ResetWebView; an in-flight init with a stale value abandons itself
    private long _lastWebRebuildMs; // rate-limits the ProcessFailed auto-rebuild (no crash loops)
    private string _baseUrl = string.Empty;
    private int _panelWidthDip = DefaultPanelWidthDip;
    private bool _isOpen;        // desired end state (target), also the sole intent flag
    private bool _windowShown;   // whether the OS window is currently shown (vs. Hide())
    private bool _inSetup;       // reentrancy guard around the message-pumping Show()/Activate()
    private bool _previewing;
    private bool _prewarmStarted;
    private bool _firstOpenVeiled; // the once-per-process activation scale dance is masked once
    private bool _warming;       // window is shown only off-screen for a warm pass, not open
    private Task _warmChain = Task.CompletedTask;

    // Slide geometry in absolute screen pixels, recomputed from the chosen monitor per show.
    // (_restX, _restY) = open position flush with the docked edge; (_offX, _offY) = parked
    // just beyond it. The slide interpolates between the two (one axis differs per edge).
    private int _winW, _winH, _restX, _restY, _offX, _offY;
    private WorkArea _work = new(0, 0, 1920, 1080); // chosen monitor's work area (drag clamps)
    private string _dock = QuickPanelLayout.DockRight;
    private string _align = QuickPanelLayout.AlignCenter;
    private int _heightPercent = QuickPanelLayout.DefaultHeightPercent;
    private double _scale = 1.0; // chosen-monitor DPI scale (physical px per DIP)

    // "Fit the dashboard" mode (QuickPanelDashboardFit): HA lays the page out at the
    // display's full work-area size and Chromium scales the rendered view to fit the panel.
    private bool _dashFit;
    private (int W, int H, double S)? _fitWanted;  // null = no override
    private (int W, int H, double S)? _fitPushed;  // what the current CoreWebView2 has applied
    private bool _fitPushing;
    private int _animFromX, _animFromY, _animToX, _animToY;
    private long _animStartMs;
    private bool _timerBoosted;
    // Lightweight jank telemetry: inter-event gaps on the UI thread reveal where frame
    // budget is burned (layout/render starves input); logged per slide / per drag.
    private long _perfLastMs;
    private int _perfEvents, _perfLate;
    private long _perfMaxGapMs;

    private void PerfReset()
    {
        _perfLastMs = 0;
        _perfEvents = 0;
        _perfLate = 0;
        _perfMaxGapMs = 0;
    }

    private void PerfSample()
    {
        var now = Environment.TickCount64;
        if (_perfLastMs > 0)
        {
            var gap = now - _perfLastMs;
            if (gap > _perfMaxGapMs) _perfMaxGapMs = gap;
            if (gap > 25) _perfLate++;
        }
        _perfLastMs = now;
        _perfEvents++;
    }

    // Live drag-to-resize state (grip on the left edge).
    private bool _dragResizing;
    private int _dragStartCursorX;
    private int _dragStartWidthPx;
    private int _dragStartWidthDip; // width at press — persist only when the drag changed it
    private int _dragMoveCount;

    // Live drag-to-resize state for the height grip (free top/bottom edge).
    private bool _heightResizing;
    private int _dragStartCursorY;
    private int _dragStartHeightPx;

    public QuickPanelWindow(QuickPanelViewModel viewModel)
    {
        ViewModel = viewModel;
        _settingsStore = App.Services.GetRequiredService<ISettingsStore>();
        InitializeComponent();
        RootGrid.DataContext = viewModel;
        // The dashboard's fit-to-panel scale follows the space it gets (panel resize, drag,
        // header changes). Hooked on the HOST, which survives ResetWebView's control swap.
        if (PanelWeb.Parent is FrameworkElement webHost)
            webHost.SizeChanged += (_, _) => ApplyDashboardFit();

        var loc = App.Services.GetRequiredService<LocalizationService>();
        ApplyFlowDirection(loc);
        loc.LanguageChanged += (_, _) => ApplyFlowDirection(loc);
        ViewModel.DashboardRequested += OnDashboardRequested;
        // A dashboard view is the bare WebView, edge to edge; favourites keep their inset.
        ApplySurfaceInset();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(QuickPanelViewModel.ShowDashboard))
                ApplySurfaceInset();
        };
        // Size changes made on the start page must re-flow this view too (shared tiles).
        ViewModel.Catalog.TileSizeChanged += (_, tile) =>
        {
            if (ViewModel.SortByCategory)
                // Deferred: this event can originate from a grip's own PointerReleased inside a
                // category section — rebuilding the sections synchronously would tear down the
                // visual tree the event is still routing through.
                DispatcherQueue.TryEnqueue(() => ViewModel.RebuildGroups());
            else
                PinnedGrid.RefreshSpans(tile);
        };

        Title = "HA Companion — Quick Panel";
        _hwnd = WindowNative.GetWindowHandle(this);

        var presenter = OverlappedPresenter.Create();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        ApplyNoBorder();

        // The opaque window is moved as a whole to slide the panel in/out — there is no
        // separate background layer to flash, and nothing lags behind the content. A short
        // high-resolution timer drives the eased motion.
        _animTimer = DispatcherQueue.CreateTimer();
        _animTimer.Interval = TimeSpan.FromMilliseconds(6);
        _animTimer.Tick += OnAnimationTick;

        _previewTimer = DispatcherQueue.CreateTimer();
        _previewTimer.Interval = TimeSpan.FromMilliseconds(1400);
        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer.Stop();
            _previewing = false;
            RootGrid.Width = _panelWidthDip; // settle on the final previewed width
            HideAnimated();
        };

        Activated += OnActivated;
        AppWindow.Hide();
    }

    /// <summary>
    /// Recomputes the slide geometry from the configured display (QuickPanelMonitor;
    /// primary by default, and the fallback when the stored display is gone), using that
    /// monitor's effective DPI. Absolute screen pixels; the target monitor is fixed (never
    /// derived from the window's own, possibly drifted, position), so the panel always
    /// opens on the chosen display and repeated opens can't walk across displays.
    /// </summary>
    private void ComputeGeometry()
    {
        var settings = _settingsStore.Load();
        _dock = settings.QuickPanelDock;
        _align = settings.QuickPanelAlign;
        _heightPercent = settings.QuickPanelHeightPercent;
        _dashFit = settings.QuickPanelDashboardFit;
        var mon = MonitorCatalog.Resolve(settings.QuickPanelMonitor);
        if (mon == IntPtr.Zero)
            mon = MonitorFromPoint(default, MONITOR_DEFAULTTOPRIMARY);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(mon, ref mi))
        {
            // Extremely unlikely; fall back to a primary-ish 1080p rectangle so we never divide
            // by a zero-sized work area.
            mi.rcWork = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        }

        var dpi = 96u;
        if (GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0)
            dpi = dpiX;

        _scale = dpi / 96.0;
        _winW = (int)Math.Round(_panelWidthDip * _scale);
        // The stored width is in DIP and may come from a wider display: 1200 DIP at 150% needs
        // 1800 px, more than a 1366-px screen has. Without this
        // the panel would spill past the left edge onto the neighbouring monitor. Clamp the
        // CONTENT width too — RootGrid is anchored to the docked edge at _panelWidthDip, so a
        // wider content in a narrower window would clip at the INNER edge, exactly where the
        // resize grip sits.
        var workWidth = mi.rcWork.Right - mi.rcWork.Left;
        if (_winW > workWidth)
        {
            _panelWidthDip = (int)Math.Floor(workWidth / _scale);
            // Re-derive the window width from the FLOORED dip — clamping only _winW left the
            // window up to scale-1 px wider than the content, showing a background strip at
            // the left edge, right under the resize grip.
            _winW = (int)Math.Round(_panelWidthDip * _scale);
        }
        _work = new WorkArea(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
        _winH = QuickPanelLayout.HeightPx(_work.Height, _heightPercent);
        PlaceAtCurrentSize();
    }

    /// <summary>
    /// Re-derives the resting and parked positions for the current <see cref="_winW"/> ×
    /// <see cref="_winH"/> — after a geometry refresh and on every live-drag step, so the
    /// docked edge always stays pinned to the monitor edge.
    /// </summary>
    private void PlaceAtCurrentSize()
    {
        var p = QuickPanelLayout.Place(_work, _winW, _winH, _dock, _align);
        (_restX, _restY, _offX, _offY) = (p.X, p.Y, p.OffX, p.OffY);
    }

    /// <summary>
    /// Puts the drag grips on the panel's free edges (see <see cref="QuickPanelLayout"/>):
    /// across the docked edge on the inner side, along it on the side facing away from the
    /// alignment. Mirroring for RTL flips what Left/Right mean, so it is compensated here;
    /// the drag math itself uses raw screen coordinates and is direction-agnostic.
    /// </summary>
    private void ApplyGripPlacement()
    {
        var rtl = RootGrid.FlowDirection == FlowDirection.RightToLeft;
        var gripOnScreenLeft = QuickPanelLayout.WidthGripOnLeft(_dock, _align);
        ResizeGrip.HorizontalAlignment = gripOnScreenLeft != rtl ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeightGrip.VerticalAlignment = QuickPanelLayout.HeightGripOnTop(_dock, _align)
            ? VerticalAlignment.Top
            : VerticalAlignment.Bottom;
    }

    /// <summary>
    /// Live width preview: shows/resizes the panel at the current width setting (bypassing
    /// auto-hide) so the user sees the size while dragging the slider; auto-hides shortly after.
    /// </summary>
    public void PreviewWidth()
    {
        _previewing = true;
        _panelWidthDip = _settingsStore.Load().QuickPanelWidth;
        if (!_windowShown)
        {
            SetTarget(true);
        }
        else
        {
            ComputeGeometry();
            LockContentWidth();
            ApplyGripPlacement();
            ApplyDashboardFit(); // the fit toggle may have changed without a size change
            ViewModel.ApplyStartView(); // the view is chosen in Settings — follow it live
            MoveWindowPx(_restX, _restY, _winW, _winH);
            _isOpen = true;
        }
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    public void Toggle() => SetTarget(!_isOpen);

    public void ShowAnimated() => SetTarget(true);

    public void HideAnimated() => SetTarget(false);

    /// <summary>
    /// Warms everything the first open would otherwise do in front of the user: loads the
    /// XAML tree (window shown once, parked beyond every display, never activated), and — as
    /// soon as HA reports connected — resolves the dashboard picker and pre-navigates the
    /// configured start dashboard in the still-hidden WebView. The first Win+Ctrl+H then
    /// slides in an already-rendered panel instead of visibly assembling it.
    /// </summary>
    public void Prewarm()
    {
        if (_prewarmStarted)
            return;
        _prewarmStarted = true;

        // The launch-time pass below usually runs before the WebSocket is up — re-run the
        // dashboard resolution once the connection is ready (it re-applies the start view,
        // which triggers the pre-navigation).
        ViewModel.Shell.PropertyChanged += OnShellConnectedWhileWarm;

        _ = WarmHiddenAsync(async () =>
        {
            ViewModel.ApplyStartView();
            await ViewModel.EnsureDashboardsAsync(); // no-op until connected (hook above)
            await WarmWebIfDashboardAsync();
        });
    }

    private async void OnShellConnectedWhileWarm(object? sender, PropertyChangedEventArgs e)
    {
        // async void on a NON-UI event (ViewModel PropertyChanged): an escaping exception
        // would rethrow on the caller's sync context instead of the XAML safety net, so this
        // handler must swallow its own failures (warming is best-effort anyway).
        try
        {
            if (e.PropertyName != nameof(ShellViewModel.IsConnected) || !ViewModel.Shell.IsConnected)
                return;
            ViewModel.Shell.PropertyChanged -= OnShellConnectedWhileWarm;
            await WarmHiddenAsync(async () =>
            {
                await ViewModel.EnsureDashboardsAsync(); // re-applies the start view -> pre-navigates
                await WarmWebIfDashboardAsync();
            });
        }
        catch (Exception ex)
        {
            Log("warm-on-connect failed: " + ex.Message);
        }
    }

    /// <summary>Spins up the WebView2 runtime while hidden when a dashboard view is active.</summary>
    private async Task WarmWebIfDashboardAsync()
    {
        if (!ViewModel.ShowDashboard)
            return; // favourites need no WebView; dashboard switches init it on demand
        try
        {
            await EnsureWebAsync();
            await Task.Delay(250); // let the just-issued pre-navigation take hold before re-hiding
        }
        catch
        {
            // WebView2 runtime missing — favourites still work; nothing to warm.
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the window shown but parked beyond the right edge of
    /// the entire virtual screen: WebView2 initialization needs a shown window, and parking it
    /// past every monitor keeps the pass invisible without stealing focus. Passes are chained
    /// so they never overlap; the hidden state is restored afterwards unless the user opened
    /// the panel mid-warm (SetTarget then upgrades the warm window with a full setup).
    /// </summary>
    private Task WarmHiddenAsync(Func<Task> work)
    {
        async Task Run(Task previous)
        {
            // Yield first: an async method runs synchronously up to its first await, and the
            // body below pumps messages (AppWindow.Show). Without the yield, a reentrant
            // WarmHiddenAsync started from that pump would read the OLD _warmChain — the
            // assignment at the bottom hasn't happened yet — and the two passes would overlap.
            await Task.Yield();
            try { await previous; } catch { /* chain must survive a failed pass */ }

            var wasShown = _windowShown;
            if (!wasShown)
            {
                _panelWidthDip = _settingsStore.Load().QuickPanelWidth;
                ComputeGeometry();
                LockContentWidth();
                MoveWindowPx(VirtualScreenRightPx() + 200, _restY, _winW, _winH);
                _warming = true;
                _windowShown = true;
                AppWindow.Show(activateWindow: false);
            }
            try
            {
                await work();
            }
            finally
            {
                _warming = false;
                if (!wasShown && !_isOpen)
                {
                    _windowShown = false;
                    AppWindow.Hide();
                }
                Log($"warm pass done shown={_windowShown} dash={ViewModel.ShowDashboard}");
            }
        }

        return _warmChain = Run(_warmChain);
    }

    private static int VirtualScreenRightPx() =>
        GetSystemMetrics(SM_XVIRTUALSCREEN) + GetSystemMetrics(SM_CXVIRTUALSCREEN);

    /// <summary>
    /// The very first Activate() of the process completes the XAML island's composition
    /// and briefly re-evaluates the rasterization scale — the embedded web content then
    /// visibly "zoom-pops" for a few frames. Masking the WebView for the first slide-in
    /// hides that once-per-process dance.
    /// </summary>
    private void VeilFirstActivation()
    {
        if (_firstOpenVeiled)
            return;
        _firstOpenVeiled = true;
        PanelWeb.Opacity = 0;
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(300);
        t.IsRepeating = false;
        t.Tick += (_, _) => PanelWeb.Opacity = 1;
        t.Start();
    }

    /// <summary>
    /// Sets the desired open/closed state and drives the panel toward it. Safe to call at any
    /// time, from anywhere (including reentrantly), and any number of times in quick succession:
    /// the last call wins and the panel always finishes settling within one animation duration.
    /// </summary>
    private void SetTarget(bool open)
    {
        _isOpen = open;

        if (!open)
        {
            // Leaving the panel also leaves edit mode (layout is already persisted live).
            ViewModel.Catalog.IsEditing = false;
            UpdateEditIcon();
        }

        Log($"target open={open} shown={_windowShown} setup={_inSetup} pos={SafePosition()} rest=({_restX}, {_restY}) off=({_offX}, {_offY}) dock={_dock}");

        // Bring the OS window up (once) before the first slide-in. Show()/Activate() pump the
        // message loop, so a queued hotkey can reenter SetTarget here — the guard makes that
        // reentrant call only update the target and return; this outer frame starts the slide.
        // A window that is only shown off-screen for a warm pass still needs the full setup
        // (park at the slide edge, activate, focus), hence the _warming escape hatch.
        if (open && (!_windowShown || _warming) && !_inSetup)
        {
            _inSetup = true;
            try
            {
                var settings = _settingsStore.Load();
                _panelWidthDip = settings.QuickPanelWidth;
                var gripVisibility = settings.QuickPanelDragResize ? Visibility.Visible : Visibility.Collapsed;
                ResizeGrip.Visibility = gripVisibility;
                HeightGrip.Visibility = gripVisibility;
                ComputeGeometry();
                LockContentWidth();
                ApplyGripPlacement();
                ApplyDashboardFit();
                MovePx(_offX, _offY); // park just off the docked edge
                _windowShown = true;
                AppWindow.Show();
                VeilFirstActivation();
                Activate();
                ApplyNoBorder();
            }
            finally
            {
                _inSetup = false;
            }

            ViewModel.ApplyStartView(); // configured default view, applied on every open
            _ = ViewModel.EnsureDashboardsAsync();
            // FocusState.Pointer focuses the first control WITHOUT drawing the keyboard focus
            // rectangle, which previously looked like a thin "selected" outline on the panel.
            if (FocusManager.FindFirstFocusableElement(RootGrid) is Control focusable)
                focusable.Focus(FocusState.Pointer);
        }

        if (_inSetup)
            return; // reentrant call: the outer frame will start the slide toward the final target

        StartOrRetargetSlide();
    }

    /// <summary>
    /// (Re)aims the slide at the current target edge, always starting from the window's actual
    /// present position so an interrupted slide reverses smoothly instead of jumping.
    /// </summary>
    private void StartOrRetargetSlide()
    {
        (_animToX, _animToY) = _isOpen ? (_restX, _restY) : (_offX, _offY);
        (_animFromX, _animFromY) = SafePosition();
        _animStartMs = Environment.TickCount64;
        if (!_animTimer.IsRunning)
            PerfReset();
        if (!_timerBoosted)
        {
            _ = TimeBeginPeriod(1); // request 1 ms timer cadence for a smooth slide
            _timerBoosted = true; // paired with TimeEndPeriod when the slide completes
        }
        _animTimer.Stop();
        _animTimer.Start();
    }

    private void OnAnimationTick(DispatcherQueueTimer sender, object args)
    {
        var elapsed = Environment.TickCount64 - _animStartMs;
        var t = Math.Clamp(elapsed / (double)AnimDurationMs, 0.0, 1.0);
        var eased = 1.0 - Math.Pow(1.0 - t, 3.0); // ease-out cubic
        // Both axes are interpolated: rest and off differ in one of them only (per docked
        // edge), so this is a straight slide; the other axis just stays where it is.
        var x = (int)Math.Round(_animFromX + (_animToX - _animFromX) * eased);
        var y = (int)Math.Round(_animFromY + (_animToY - _animFromY) * eased);
        MovePx(x, y);
        PerfSample();

        if (t < 1.0)
            return;

        // Reached the target: stop the clock and snap exactly onto the target edge so rounding
        // can never leave a one-pixel sliver behind.
        _animTimer.Stop();
        if (_timerBoosted)
        {
            _ = TimeEndPeriod(1);
            _timerBoosted = false;
        }

        MovePx(_animToX, _animToY);
        if (!_isOpen)
        {
            _windowShown = false;
            AppWindow.Hide();
        }
        Log($"settled open={_isOpen} pos=({_animToX}, {_animToY}) parked={!_isOpen} perf: ticks={_perfEvents} late={_perfLate} maxGap={_perfMaxGapMs}ms");
    }

    private void ApplyNoBorder()
    {
        // Paint the 1 px Win11 window outline in the panel's own dark colour so it can never
        // read as a thin white "selected" frame; keep crisp (non-rounded) corners.
        var borderColor = 0x00202020; // COLORREF 0x00BBGGRR ≈ dark panel base
        _ = DwmSetWindowAttribute(_hwnd, 34, ref borderColor, sizeof(int));
        var doNotRound = 1;
        _ = DwmSetWindowAttribute(_hwnd, 33, ref doNotRound, sizeof(int));
    }

    private void MoveWindowPx(int x, int y, int w, int h) =>
        _ = SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

    /// <summary>
    /// Slide step: a plain MOVE at constant size — measured on the target machine, this is
    /// the only slide mechanism whose ticks stay on budget with an embedded WebView.
    /// For the record, both "cleverer" variants were built and reverted: animating the
    /// window WIDTH rebuilds the island swapchain per 6 ms tick (visible hang), and a
    /// static window with content-translate + SetWindowRgn cropping stalled the UI thread
    /// 250+ ms per slide, as did intercepting WM_DPICHANGED (it fights the island's own
    /// monitor tracking — repeated full re-rasterizations). Moving across the monitor edge
    /// can make a differently-scaled neighbour briefly re-rasterize the web content
    /// mid-slide; the all-mode sidebar CSS and the camera-URL normalization keep that
    /// residue harmless — smoothness wins the remaining trade-off (user decision).
    /// </summary>
    private void MovePx(int x, int y) => MoveWindowPx(x, y, _winW, _winH);


    /// <summary>
    /// Fixes the content root to the full panel width, anchored to the window edge OPPOSITE
    /// the width grip (for side docks: the docked edge, pinned to the monitor edge), so
    /// intermediate window widths (live drag-resize between throttle steps) crop or reveal at
    /// the moving grip edge while the content itself stands perfectly still — anchored to the
    /// grip edge, the whole dashboard visibly rode along with every drag step.
    /// </summary>
    private void LockContentWidth()
    {
        RootGrid.HorizontalAlignment = QuickPanelLayout.WidthGripOnLeft(_dock, _align)
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Left;
        RootGrid.Width = _panelWidthDip;
    }

    private (int X, int Y) SafePosition()
    {
        if (GetWindowRect(_hwnd, out var r))
            return (r.Left, r.Top);
        return _isOpen ? (_offX, _offY) : (_restX, _restY);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated
            && _isOpen
            && !_previewing
            && _settingsStore.Load().AutoHideQuickPanel)
        {
            HideAnimated();
        }
    }

    // ----- embedded HA dashboard (WebView) -----

    /// <summary>
    /// Fit mode: sizes the WebView control to the reference (the chosen display's work area,
    /// in DIP) scaled to fit the space the panel offers, centred — and asks Chromium to lay
    /// the page out at the reference size and scale its rendered view by the same factor, so
    /// the scaled page fills the control exactly. The card layout is therefore the full-screen
    /// one at every panel size; a bigger panel just shows a bigger picture. Off: the control
    /// stretches and the page reflows at 100 % as before.
    /// </summary>
    private void ApplyDashboardFit()
    {
        var host = PanelWeb.Parent as FrameworkElement;
        var refW = _work.Width / _scale;
        var refH = _work.Height / _scale;
        var s = _dashFit && host is not null
            ? QuickPanelLayout.FitScale(host.ActualWidth, host.ActualHeight, refW, refH)
            : 0;

        if (s <= 0)
        {
            PanelWeb.Width = double.NaN;
            PanelWeb.Height = double.NaN;
            PanelWeb.HorizontalAlignment = HorizontalAlignment.Stretch;
            PanelWeb.VerticalAlignment = VerticalAlignment.Stretch;
            _fitWanted = null;
        }
        else
        {
            var w = (int)Math.Round(refW);
            var h = (int)Math.Round(refH);
            PanelWeb.Width = w * s;
            PanelWeb.Height = h * s;
            PanelWeb.HorizontalAlignment = HorizontalAlignment.Center;
            PanelWeb.VerticalAlignment = VerticalAlignment.Center;
            _fitWanted = (w, h, Math.Round(s, 4));
        }
        _ = PushDashboardFitAsync();
    }

    /// <summary>
    /// Sends the wanted metrics override to the current CoreWebView2 (DevTools protocol,
    /// Emulation.setDeviceMetricsOverride with <c>scale</c>), or clears it. Coalesced: live
    /// drag-resize fires many size changes, but only one call is in flight and the last
    /// wanted state always wins. A WebView that is not initialized yet is skipped — init
    /// calls back in here once it is ready.
    /// </summary>
    private async Task PushDashboardFitAsync()
    {
        if (_fitPushing)
            return; // the running loop below re-reads _fitWanted before it finishes
        _fitPushing = true;
        try
        {
            while (true)
            {
                var core = PanelWeb.CoreWebView2;
                var wanted = _fitWanted;
                if (core is null || wanted == _fitPushed)
                    return;
                if (wanted is { } f)
                {
                    var json = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        width = f.W,
                        height = f.H,
                        deviceScaleFactor = 0, // keep the real DPI; only lay out at W×H and scale
                        mobile = false,
                        scale = f.S,
                    });
                    await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", json);
                }
                else
                {
                    await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
                }
                if (core == PanelWeb.CoreWebView2)
                    _fitPushed = wanted;
            }
        }
        catch (Exception ex)
        {
            // Closed/swapped control or a protocol refusal: the dashboard still works, just
            // unscaled. Logged so a broken fit mode is diagnosable.
            Log("dashboard fit failed: " + ex.Message);
        }
        finally
        {
            _fitPushing = false;
        }
    }

    private async void OnDashboardRequested(object? sender, QuickDashboard dashboard)
    {
        try
        {
            await EnsureWebAsync();
            // Empty url_path = the default dashboard → navigate to the site root.
            var url = string.IsNullOrEmpty(dashboard.UrlPath) ? _baseUrl : $"{_baseUrl}/{dashboard.UrlPath}";
            PanelWeb.CoreWebView2?.Navigate(url);
        }
        catch
        {
            // If the WebView runtime is missing the panel simply stays on Favourites.
        }
    }

    private async Task EnsureWebAsync()
    {
        var task = _webInitTask ??= InitWebAsync();
        try
        {
            await task;
        }
        catch
        {
            // Don't cache a faulted init forever — a transient failure (e.g. WebView2
            // hiccup) would otherwise disable the dashboard view until app restart.
            if (_webInitTask == task)
                _webInitTask = null;
            throw;
        }
    }

    /// <summary>
    /// Forget the initialized WebView so the next dashboard view rebuilds it from current
    /// settings. Needed when the HA URL/token/certificate option changes: the cached
    /// CoreWebView2 keeps the OLD origin in its navigation + certificate handlers and the
    /// OLD token in its injected script, which would otherwise persist until app restart.
    /// </summary>
    public void ResetWebView()
    {
        // Forgetting the task is not enough: a CoreWebView2 cannot be re-pointed. Its navigation
        // and certificate handlers stay bound to the old origin, and its document-created scripts
        // — one of which CONTAINS the old token — can only be dropped by disposing the control.
        // Swapping in a fresh WebView2 is the only way to make the reset real.
        var stale = PanelWeb;
        var host = stale.Parent as Grid;
        if (host is null)
            return; // unexpected layout — leave the panel as it is (state untouched, above all the gen)

        _webResetGen++;    // an in-flight InitWebAsync sees this and abandons itself
        _webInitTask = null;

        var index = host.Children.IndexOf(stale);
        host.Children.Remove(stale);
        try { stale.Close(); }
        catch (Exception) { /* already torn down */ }

        var fresh = new Microsoft.UI.Xaml.Controls.WebView2 { FlowDirection = FlowDirection.LeftToRight };
        // Re-create the XAML binding that governed the old control (it lived in markup).
        fresh.SetBinding(UIElement.VisibilityProperty, new Microsoft.UI.Xaml.Data.Binding
        {
            Path = new PropertyPath(nameof(ViewModel.ShowDashboard)),
            Converter = (Microsoft.UI.Xaml.Data.IValueConverter)((FrameworkElement)Content).Resources["BoolToVisibility"],
        });
        Grid.SetRow(fresh, Grid.GetRow(stale));
        Grid.SetColumn(fresh, Grid.GetColumn(stale));
        host.Children.Insert(index < 0 ? host.Children.Count : index, fresh);
        PanelWeb = fresh;
        _fitPushed = null;   // the fresh CoreWebView2 has no emulation applied yet
        ApplyDashboardFit(); // size the fresh control; the override follows once it is initialized

        ViewModel.ApplyStartView();
        // ApplyStartView only ASSIGNS the selection; when it is unchanged (token-only change,
        // same dashboard) no property-change fires, nothing re-initializes the fresh control,
        // and the panel would show an empty white WebView. Re-request the current dashboard
        // explicitly instead of relying on the change notification.
        //
        // Hidden window: WebView2 initialization needs a SHOWN window (the reason
        // WarmHiddenAsync exists) — starting it here directly could leave _webInitTask
        // permanently pending and kill the dashboard view for the session. Run the re-request
        // as a warm pass instead: parked off-screen, init + navigate, re-hidden.
        if (ViewModel.ShowDashboard && ViewModel.SelectedDashboard is { } current)
        {
            // `_windowShown && !_warming`, mirroring SetTarget: during a warm pass the window
            // only LOOKS shown — its pass will re-hide it, which would yank the window out from
            // under a direct init. Routing through the warm chain also serializes with any pass
            // already in flight.
            if (_windowShown && !_warming)
            {
                OnDashboardRequested(this, current);
            }
            else
            {
                _ = WarmHiddenAsync(async () =>
                {
                    try
                    {
                        await EnsureWebAsync();
                        var url = string.IsNullOrEmpty(current.UrlPath)
                            ? _baseUrl
                            : $"{_baseUrl}/{current.UrlPath}";
                        PanelWeb.CoreWebView2?.Navigate(url);
                        await Task.Delay(250); // let the navigation take hold before re-hiding
                    }
                    catch
                    {
                        // WebView2 runtime missing — favourites still work.
                    }
                });
            }
        }
    }

    /// <summary>The configured HA origin as of right now (never a captured snapshot).</summary>
    private Uri CurrentBaseUri()
    {
        var url = _settingsStore.Load().BaseUrl.TrimEnd('/');
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri
            : new Uri(_baseUrl, UriKind.Absolute); // settings became unusable — keep the init-time origin
    }

    private async Task InitWebAsync()
    {
        // Capture ONCE: both the control and the reset generation. A ResetWebView while one of
        // the awaits below is pending swaps PanelWeb for a fresh control — this (now stale) init
        // must keep talking to the OLD control it started on (which is closed, so it throws
        // harmlessly) and must never inject its captured URL/token into the NEW one.
        var web = PanelWeb;
        var gen = _webResetGen;
        var settings = _settingsStore.Load();
        var baseUrl = settings.BaseUrl.TrimEnd('/');

        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HaCompanion", "WebView2Panel");
        var env = await CoreWebView2Environment.CreateWithOptionsAsync(
            null, userDataFolder, new CoreWebView2EnvironmentOptions());
        if (gen != _webResetGen)
            throw new OperationCanceledException("WebView was reset during initialization.");
        // InPrivate: a persistent profile would flush the seeded hassTokens localStorage
        // entry to disk in cleartext, defeating the DPAPI protection of settings.json and
        // outliving token rotation. The auth script re-seeds the token per document, so an
        // in-memory profile keeps auto-login working with nothing written to disk.
        var controllerOptions = env.CreateCoreWebView2ControllerOptions();
        controllerOptions.IsInPrivateModeEnabled = true;
        await web.EnsureCoreWebView2Async(env, controllerOptions);
        if (gen != _webResetGen)
            throw new OperationCanceledException("WebView was reset during initialization.");

        _baseUrl = baseUrl; // publish only once this init is known to be the current one
        var baseUri = new Uri(baseUrl, UriKind.Absolute);
        // Both callbacks read live settings: turning the certificate exception back off must
        // take effect immediately, not after a restart.
        WebViewHardening.Apply(web.CoreWebView2, CurrentBaseUri,
            () => _settingsStore.Load().IgnoreCertificateErrors);

        await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
            HaWebViewScripts.BuildAuthScript(baseUri, settings.Token));
        // HA's own menus are hidden unless the user opted in (Settings → quick panel).
        // Document-created scripts are fixed per control: toggling rebuilds it (ResetWebView).
        if (HaWebViewScripts.BuildHideChromeScript(
                hideHeader: !settings.QuickPanelShowHaHeader,
                hideSidebar: !settings.QuickPanelShowHaSidebar) is { } hideChrome)
            await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(hideChrome);
        // Collapsed sidebar: seeded per document, so every panel load starts collapsed even
        // after the user expanded it with HA's own ☰ (the panel profile is InPrivate anyway).
        if (settings.QuickPanelShowHaSidebar && settings.QuickPanelHaSidebarCollapsed)
            await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                HaWebViewScripts.BuildCollapsedSidebarScript(baseUri));
        await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
            HaWebViewScripts.CameraStillFixScript);

        // Fit mode: apply the metrics override to this (new) CoreWebView2, and re-assert it
        // after each navigation — cheap, and robust should a navigation reset the emulation.
        _fitPushed = null;
        ApplyDashboardFit();
        web.CoreWebView2.NavigationCompleted += (_, _) =>
        {
            if (web != PanelWeb)
                return; // a control swapped out by ResetWebView
            _fitPushed = null;
            _ = PushDashboardFitAsync();
        };

        // A dead browser process (crash, AV kill, OOM) leaves this control a husk: every
        // Navigate silently no-ops and the dashboard view is blank for the rest of the
        // session while favourites keep working. Rebuild automatically instead — the swap
        // machinery exists precisely for this. Rate-limited so a crash loop cannot spin.
        web.CoreWebView2.ProcessFailed += (_, e) =>
        {
            var now = Environment.TickCount64;
            if (now - _lastWebRebuildMs < 15_000)
                return; // a crash loop must not spin rebuilds
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                _lastWebRebuildMs = now;
                Log("webview BROWSER process died — rebuilding the control");
                DispatcherQueue.TryEnqueue(ResetWebView);
            }
            else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                _lastWebRebuildMs = now;
                Log("webview renderer died — reloading");
                DispatcherQueue.TryEnqueue(() => { try { web.CoreWebView2?.Reload(); } catch { } });
            }
            // Everything else (unresponsive renderer, helper crashes) recovers on its own.
        };
    }

    private void OnEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        HideAnimated();
    }

    // ----- edit mode -----

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.Catalog.IsEditing = !ViewModel.Catalog.IsEditing;
        UpdateEditIcon();
    }

    private void UpdateEditIcon()
    {
        var editing = ViewModel.Catalog.IsEditing;
        // Explicit escapes — literal PUA glyph characters once got silently lost in a file
        // rewrite, leaving the button icon permanently blank after the first click.
        EditIcon.Glyph = editing ? "\uE73E" : "\uE70F"; // CheckMark / Edit (pencil)
        var label = App.Services.GetRequiredService<LocalizationService>()[editing ? "Tip_Done" : "Tip_Edit"];
        ToolTipService.SetToolTip(EditButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(EditButton, label);
    }

    private void AddTileButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        ViewModel.Catalog.FilterCandidates(string.Empty);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        ViewModel.Catalog.FilterCandidates(SearchBox.Text);

    private void SearchResult_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is EntityTileViewModel tile)
        {
            ViewModel.Catalog.TogglePin(tile);
            ViewModel.Catalog.FilterCandidates(SearchBox.Text);
        }
    }

    private void Unpin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            ViewModel.Catalog.TogglePin(tile);
    }

    private async void Pinned_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (ViewModel.Catalog.IsEditing)
            return; // in edit mode taps are for arranging, not switching
        if (e.ClickedItem is EntityTileViewModel tile)
            await tile.ToggleCommand.ExecuteAsync(null);
    }

    // ----- hand-drag tile resize (corner grip; click still cycles the presets) -----

    private const double TileCellWidth = 112;  // must match the VariableSizedWrapGrid ItemWidth
    private const double TileCellHeight = 108; // must match the VariableSizedWrapGrid ItemHeight

    private readonly TileResizeDrag _tileResize = new();

    private void ResizeGripTile_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
        {
            // The owning grid (flat or per-category) is found from the grip via the visual tree.
            _tileResize.Begin((UIElement)sender, e, tile, TileCellWidth, TileCellHeight);
            e.Handled = true; // keep the press from starting an item drag
        }
    }

    private void ResizeGripTile_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_tileResize.Update(e))
            e.Handled = true;
    }

    private void ResizeGripTile_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var (tile, moved) = _tileResize.End((UIElement)sender, e);
        if (tile is null)
            return;
        if (moved)
            ViewModel.Catalog.SetTileSpans(tile, tile.ColSpan, tile.RowSpan); // persist the dragged size
        else
            ViewModel.Catalog.CycleTileSize(tile); // plain click: next preset
        e.Handled = true;
    }

    private void ResizeGripTile_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        var (tile, moved) = _tileResize.End(null, e);
        if (tile is not null && moved)
            ViewModel.Catalog.SetTileSpans(tile, tile.ColSpan, tile.RowSpan);
    }

    // ----- manual tile reorder (built-in GridView reorder doesn't work on a
    //       VariableSizedWrapGrid, so drag-and-drop is handled explicitly). While the
    //       drag is in flight the other tiles rearrange reactively: every DragOver maps
    //       the pointer to an insertion slot and live-moves the dragged tile there. -----

    private EntityTileViewModel? _draggedTile;
    private long _lastLiveMoveMs;

    private void PinnedGrid_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _draggedTile = e.Items.FirstOrDefault() as EntityTileViewModel;
        e.Data.RequestedOperation = DataPackageOperation.Move;
    }

    private void PinnedGrid_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) =>
        _draggedTile = null; // also covers drops outside the grid

    private void PinnedGrid_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedTile is null || ViewModel.SortByCategory)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Move;
        LiveReorder(e.GetPosition(PinnedGrid));
    }

    private void PinnedGrid_Drop(object sender, DragEventArgs e)
    {
        // Final settle (usually a no-op — the tile was already live-moved while dragging).
        if (_draggedTile is not null && !ViewModel.SortByCategory)
        {
            _lastLiveMoveMs = 0; // bypass the debounce for the definitive drop position
            LiveReorder(e.GetPosition(PinnedGrid));
        }
        _draggedTile = null;
    }

    /// <summary>
    /// Move the dragged tile to the slot under the pointer so the grid re-flows while the drag
    /// is still in progress. Debounced: right after a move the geometry shifts under the pointer,
    /// and recomputing immediately would oscillate between the old and new slot.
    /// </summary>
    private void LiveReorder(global::Windows.Foundation.Point position)
    {
        if (Environment.TickCount64 - _lastLiveMoveMs < 150)
            return;

        var source = ViewModel.Catalog.Pinned;
        var from = source.IndexOf(_draggedTile!);
        if (from < 0)
            return;

        var to = TileDragHelper.InsertionIndex(PinnedGrid, position, source.Count);
        if (to > from)
            to--;
        to = Math.Clamp(to, 0, source.Count - 1);
        if (to != from)
        {
            source.Move(from, to); // persisted via the catalog's CollectionChanged handler
            _lastLiveMoveMs = Environment.TickCount64;
        }
    }

    private void ApplyFlowDirection(LocalizationService loc)
    {
        RootGrid.FlowDirection = loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        ApplyGripPlacement(); // keeps the width grip on the inner edge under mirroring
    }

    // ----- live drag-to-resize (inner-edge grip) -----

    private void ResizeGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not UIElement grip)
            return;
        _ = GetCursorPos(out var pt);
        _dragStartCursorX = pt.X;
        _dragStartWidthPx = _winW;
        _dragStartWidthDip = _panelWidthDip;
        _dragMoveCount = 0;
        PerfReset();
        _dragResizing = grip.CapturePointer(e.Pointer);
        Log($"grip pressed captured={_dragResizing} startWpx={_dragStartWidthPx} cursorX={pt.X}");
        e.Handled = true;
    }

    private void ResizeGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragResizing)
            return;
        _dragMoveCount++;
        _ = GetCursorPos(out var pt);
        // Screen-space delta keeps the drag stable even though the grabbed edge moves under it.
        // Dragging the grip outward widens the panel; the sign (and ×2 for a centred bar)
        // depends on the docked edge and the alignment.
        var dx = pt.X - _dragStartCursorX;
        var widthPx = _dragStartWidthPx + QuickPanelLayout.WidthGrowth(dx, _dock, _align);
        // The only upper bound is the display itself (a top/bottom bar may span all of it):
        // dragging past the opposite edge would take the grip itself off-screen, with no way
        // to drag back.
        var maxDipHere = Math.Max(QuickPanelLayout.MinWidthDip, (int)Math.Floor(_work.Width / _scale));
        var dip = Math.Clamp((int)Math.Round(widthPx / _scale), QuickPanelLayout.MinWidthDip, maxDipHere);
        _panelWidthDip = dip;
        _winW = (int)Math.Round(dip * _scale);
        PlaceAtCurrentSize();   // the docked edge stays pinned to the monitor edge
        RootGrid.Width = dip;   // native content re-flows per move — instant
        MoveWindowPx(_restX, _restY, _winW, _winH);
        PerfSample();
        e.Handled = true;
    }

    private void ResizeGrip_PointerReleased(object sender, PointerRoutedEventArgs e) => EndDragResize(sender, e);

    private void ResizeGrip_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndDragResize(sender, e);

    private void EndDragResize(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragResizing)
            return;
        _dragResizing = false;
        if (sender is UIElement grip)
            grip.ReleasePointerCapture(e.Pointer);
        RootGrid.Width = _panelWidthDip;
        Log($"grip released moves={_dragMoveCount} finalWpx={_winW} dip={_panelWidthDip} perf: moves={_perfEvents} late={_perfLate} maxGap={_perfMaxGapMs}ms");

        // Persist ONLY the width (Update, not a whole snapshot) so this can never revert a
        // field another component wrote while the user was dragging — and only when the drag
        // actually CHANGED it: a bare click (or a zero-delta jitter move) on the grip would
        // otherwise persist the monitor-clamped value (e.g. 900→819 on a small screen),
        // silently shrinking the stored width the user chose for their bigger display.
        if (_dragMoveCount > 0 && _panelWidthDip != _dragStartWidthDip)
        {
            var widthDip = _panelWidthDip;
            _settingsStore.Update(s => s.QuickPanelWidth = widthDip);
        }
        e.Handled = true;
    }

    // ----- live drag-to-resize (height grip on the free top or bottom edge) -----

    private void HeightGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not UIElement grip)
            return;
        _ = GetCursorPos(out var pt);
        _dragStartCursorY = pt.Y;
        _dragStartHeightPx = _winH;
        _dragMoveCount = 0;
        PerfReset();
        _heightResizing = grip.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void HeightGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_heightResizing)
            return;
        _dragMoveCount++;
        _ = GetCursorPos(out var pt);
        var dy = pt.Y - _dragStartCursorY;
        // Dragging the grip outward grows the panel. A side-docked panel centred along its edge
        // grows at both ends, so the grabbed edge follows the cursor only if the height changes
        // by twice the cursor travel (QuickPanelLayout.HeightGrowth).
        var delta = QuickPanelLayout.HeightGrowth(dy, _dock, _align);
        var minPx = QuickPanelLayout.HeightPx(_work.Height, QuickPanelLayout.MinHeightPercent);
        _winH = Math.Clamp(_dragStartHeightPx + delta, minPx, Math.Max(minPx, _work.Height));
        PlaceAtCurrentSize();
        MoveWindowPx(_restX, _restY, _winW, _winH);
        PerfSample();
        e.Handled = true;
    }

    private void HeightGrip_PointerReleased(object sender, PointerRoutedEventArgs e) => EndHeightResize(sender, e);

    private void HeightGrip_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndHeightResize(sender, e);

    private void EndHeightResize(object sender, PointerRoutedEventArgs e)
    {
        if (!_heightResizing)
            return;
        _heightResizing = false;
        if (sender is UIElement grip)
            grip.ReleasePointerCapture(e.Pointer);

        // The height is stored as a percentage of the work area, so it carries over to other
        // displays/resolutions. Snap the window onto exactly that stored value (≤ 0.5 % off),
        // so the next open looks identical to what the user let go of.
        var pct = QuickPanelLayout.HeightPercent(_winH, _work.Height);
        _winH = QuickPanelLayout.HeightPx(_work.Height, pct);
        PlaceAtCurrentSize();
        MoveWindowPx(_restX, _restY, _winW, _winH);
        Log($"height grip released moves={_dragMoveCount} finalHpx={_winH} pct={pct} perf: moves={_perfEvents} late={_perfLate} maxGap={_perfMaxGapMs}ms");

        // Same rule as the width grip: persist only this field, and only when it changed.
        if (_dragMoveCount > 0 && pct != _heightPercent)
        {
            _heightPercent = pct;
            _settingsStore.Update(s => s.QuickPanelHeightPercent = pct);
        }
        e.Handled = true;
    }


    // ----- Ctrl+K quick launcher: search any actionable entity and trigger it -----

    private void OnLauncherAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.ShowFavorites)
            LauncherFlyout.ShowAt(LauncherButton);
    }

    private void LauncherFlyout_Opened(object sender, object e)
    {
        LauncherBox.Text = string.Empty;
        LauncherBox.ItemsSource = SearchActionable(string.Empty);
        LauncherBox.Focus(FocusState.Programmatic);
    }

    private IReadOnlyList<EntityTileViewModel> SearchActionable(string query) =>
        ViewModel.Catalog.SearchTiles(query, actionableOnly: true);

    private void LauncherBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            sender.ItemsSource = SearchActionable(sender.Text);
    }

    // Only QuerySubmitted (it also fires after a suggestion click, with ChosenSuggestion set) —
    // handling SuggestionChosen as well would trigger the entity twice.
    private void LauncherBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var tile = args.ChosenSuggestion as EntityTileViewModel
                   ?? (SearchActionable(args.QueryText) is { Count: > 0 } results ? results[0] : null);
        if (tile is null)
            return;
        LauncherFlyout.Hide();
        App.Services.GetRequiredService<IEntityActionService>().Trigger(tile.EntityId);
    }

    // ----- tile context flyout (stage-2 controls: brightness / temperature / media) -----

#pragma warning disable CA1822
    private void TileFlyout_Opening(object sender, object e)
    {
        // No controls for this domain (switch, script, sensor, ...): don't show an empty flyout.
        if (sender is Flyout flyout && flyout.Target is FrameworkElement fe
            && fe.DataContext is EntityTileViewModel tile
            && !(tile.HasBrightness || tile.HasColor || tile.HasColorTemp || tile.HasClimate || tile.HasMedia))
            flyout.Hide();
    }
#pragma warning restore CA1822

    private void BrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // Programmatic updates (WebSocket refresh) leave the slider unfocused — only a user
        // interaction may fire the service call, otherwise every state echo would re-send.
        if (sender is Slider slider && slider.FocusState != FocusState.Unfocused
            && slider.DataContext is EntityTileViewModel tile)
            tile.SetBrightness(e.NewValue);
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (sender is Slider slider && slider.FocusState != FocusState.Unfocused
            && slider.DataContext is EntityTileViewModel tile)
            tile.SetVolume(e.NewValue);
    }

    private void TempDown_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            tile.NudgeTemperature(-0.5);
    }

    private void TempUp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            tile.NudgeTemperature(+0.5);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            tile.PlayPause();
    }

    private void TilePlayPause_Click(object sender, RoutedEventArgs e)
    {
        // The inline overlay button; Button swallows the pointer, so the item click
        // (ToggleCommand) does not fire — same mechanics as the unpin button.
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            tile.PlayPause();
    }

    private void PrevTrack_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            tile.PreviousTrack();
    }

    private void NextTrack_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EntityTileViewModel tile)
            tile.NextTrack();
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ColorSwatchViewModel swatch)
            swatch.Apply();
    }

    private void ColorTempSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (sender is Slider slider && slider.FocusState != FocusState.Unfocused
            && slider.DataContext is EntityTileViewModel tile)
            tile.SetColorTemp(e.NewValue);
    }

    // ----- diagnostics -----

    /// <summary>
    /// Appends a timestamped line to %LOCALAPPDATA%\HaCompanion\panel.log. Best-effort and
    /// never throws — used to capture the show/hide/settle sequence when reproducing the
    /// rapid-toggle behaviour. Kept tiny (two events per open/close cycle).
    /// </summary>
    private static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HaCompanion");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "panel.log");
            if (File.Exists(file) && new FileInfo(file).Length > 512_000)
                File.Delete(file); // cap the diagnostics log instead of growing forever
            File.AppendAllText(file, $"{Environment.TickCount64,12} {message}\n");
        }
        catch
        {
            // diagnostics only — losing a log line must never affect the panel
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);


    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uPeriod);

    /// <summary>
    /// The dashboard view is the bare WebView filling the panel; only the favourite tiles keep
    /// the inset and the toolbar row spacing.
    /// </summary>
    private void ApplySurfaceInset()
    {
        var dashboard = ViewModel.ShowDashboard;
        PanelSurface.Padding = dashboard ? new Thickness(0) : new Thickness(16, 14, 16, 12);
        PanelSurface.RowSpacing = dashboard ? 0 : 10;
    }
}
