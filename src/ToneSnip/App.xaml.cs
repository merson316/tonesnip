using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using ToneSnip.App.Capture;
using ToneSnip.App.Interop;
using ToneSnip.App.Output;
using ToneSnip.Core.Capture;
using ToneSnip.Core.Config;
using ToneSnip.Core.Diagnostics;
using ToneSnip.Core.Geometry;
using ToneSnip.Core.Hotkeys;
using ToneSnip.Windows.Hotkeys;
using ToneSnip.Windows.Imaging;
using ToneSnip.Windows.Interop;
using ToneSnip.Windows.Tray;
using Win32 = ToneSnip.Windows.Overlay.Win32;
using Shell = ToneSnip.Windows.Shell;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using SettingsWindow = ToneSnip.App.Settings.SettingsWindow;

namespace ToneSnip.App;

[SuppressMessage("Design", "CA1001", Justification = "The application object lives as long as the process; the exit paths dispose what it owns.")]
public partial class App : Application
{
    public static new App Current => (App)Application.Current;
    public StartupCommand? Command { get; set; }
    public ILog Log { get; } = new FileLog(AppPaths.LogPath);
    public SnipSettings Settings { get; private set; } = new();
    public event Action? SettingsChanged;
    public FrameGrabber Grabber { get; private set; } = null!;
    public OutputPipeline Output { get; private set; } = null!;
    public SnipSession Session { get; private set; } = null!;
    public KeyboardHook Hook { get; private set; } = null!;
    public ToastService Toasts { get; private set; } = null!;
    public SnipHistory History { get; private set; } = null!;
    public CaptureResult? LastResult { get; private set; }
    /// <summary>The mode the last snip was started with, from any source; set only by <see cref="StartSnip"/>. The
    /// tray flyout preselects it.</summary>
    public SnipMode LastMode { get; private set; } = SnipMode.Rectangle;
    /// <summary>Reduced copy of the last frozen HDR frame, for the settings preview, packed while idle
    /// (<see cref="PackPreviewFrame"/>). Full frames are not retained.</summary>
    /// <remarks>A class rather than a tuple: written on a pool thread and read on the UI thread, a reference swaps
    /// atomically where a two-field struct could be read torn.</remarks>
    public Settings.PreviewSnapshot? PreviewFrame { get; private set; }
    public List<OutputInfo> KnownOutputs { get; private set; } = new();
    public IntRect PrimaryMonitor { get; set; } = new(0, 0, 1920, 1080);

    /// <summary>The save folder's last known image count and size, shown by the history flyout until its own scan
    /// completes.</summary>
    public (int Count, long Bytes)? FolderTotals { get; set; }

    /// <summary>The UI thread's dispatcher queue.</summary>
    public DispatcherQueue Ui { get; } = DispatcherQueue.GetForCurrentThread();
    public void RunOnUi(Action a) => Ui.TryEnqueue(() => a());

    private TrayIcon? _tray;
    private Tray.HistoryFlyout? _flyout;
    private SettingsWindow? _settingsWindow;
    /// <summary>Open editors. A WinUI Window with no reference is collected even while on screen.</summary>
    private readonly List<Viewer.ViewerWindow> _viewers = new();
    private IDisposable? _hostPipe;
    private MessageWindow? _messages;
    private DispatcherQueueTimer? _snipDelay;
    private (SnipMode Mode, int Delay)? _pendingSnip;
    private bool _paused;
    private readonly MemoryReclaimer _memory;
    public bool Paused { get => _paused; set { _paused = value; Hook.Paused = value; _tray?.SetTooltip(value ? "ToneSnip (hotkeys paused)" : "ToneSnip"); Log.Info(value ? "hotkeys paused" : "hotkeys resumed"); } }

    public App()
    {
        InitializeComponent();
        // A tray app has no main window: otherwise the process exits when the last XAML window closes. Quit() calls
        // Exit() explicitly.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        _memory = new MemoryReclaimer(Log, () => Grabber, () => Session, () => Hook, () =>
        {
            // An open Settings window is showing the preview and would only decode the frame again at its next render;
            // its close packs it instead.
            if (Volatile.Read(ref _settingsWindow) == null) PackPreviewFrame();
        }, AnyWindowOpen);
    }

    /// <summary>
    /// Startup, fenced: a failure is logged and the process exits, releasing the single-instance mutex, rather than
    /// lingering with no tray icon or host pipe.
    /// </summary>
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try { Launch(); }
        catch (Exception ex)
        {
            try { Log.Error("startup failed: " + ex); } catch { }
            try { _hostPipe?.Dispose(); _tray?.Dispose(); _messages?.Dispose(); Hook?.Dispose(); Grabber?.Dispose(); Toasts?.Dispose(); } catch { }
            Exit();
        }
    }

    private void Launch()
    {
        Directory.CreateDirectory(AppPaths.Dir);
        (Settings, string? err) = SnipSettingsFile.Load(AppPaths.SettingsPath);
        if (err != null) Log.Warn("settings: " + err);
        Log.Info($"ToneSnip {typeof(App).Assembly.GetName().Version} started, pid {Environment.ProcessId}");
        // Logged so a report from Remote Desktop, a VM or with transparency off explains its look.
        if (!Theme.Backdrop.UseMica) Log.Debug("backdrop: Mica unavailable; the settings and editor windows paint a solid root");
        Theme.ThemeManager.Apply(Settings.Theme);
        Theme.ThemeManager.Start();
        UnhandledException += (_, ex) => { Log.Error("unhandled: " + ex.Exception); ex.Handled = true; };

#if TONESNIP_HARNESS
        if (StartSideMode()) return;   // App.SideModes.cs
#endif

        DebugHooks.AttachMemoryProbe(Log);
        Grabber = new FrameGrabber(() => Settings, Log);
        Grabber.Grabbed += o =>
        {
            KnownOutputs = o.Select(x => x.Info).ToList();
            CapturedOutput? hdr = o.FirstOrDefault(x => x.ReadableHdr != null);
            if (hdr?.ReadableHdr is { } frame)
            {
                // Off the grab, which runs this handler before it returns: the overlay, or a full-screen snip's build,
                // does not wait for a preview. The snip may release the frame before this runs (an Escape straight
                // away); the last preview then stays.
                OutputInfo info = hdr.Info;
                _ = Task.Run(() =>
                {
                    // The Settings preview is 860 DIP wide, so aim for about 1290 physical pixels (150 % scale).
                    int step = Math.Max(1, (int)Math.Round(frame.Width / 1290.0));
                    try { PreviewFrame = new Settings.PreviewSnapshot(frame.Downsample(step), info); }
                    catch (ObjectDisposedException) { }   // released by the snip first
                    catch (Core.Hdr.HdrFrameLostException) { }   // logged where it was found
                    // Anything else (the device busy past its budget, out of memory) costs only the preview, not the snip.
                    catch (Exception e) { Log.Warn("settings preview: the HDR frame was not downsampled: " + e.Message); }
                });
            }
        };
#if TONESNIP_HARNESS
        if (StartMemTest()) return;   // the memory harness needs the grabber and its Grabbed handler, but nothing below
#endif
        Output = new OutputPipeline(() => Settings, Log);
        Output.KeepAlive = s => s.AfterSelect == "edit";
        Output.Accent = () => Theme.ThemeManager.AccentArgb;
        CaptureResult.Encode = Bitmaps.EncodePng;
        CaptureResult.ClipToLassoSetting = () => Settings.Annotate.ClipToLasso;
        CaptureResult.Decode = Bitmaps.Decode;
        CaptureResult.Log = Log;
        Toasts = new ToastService(Log);
        Toasts.Opened += r => OpenViewer(r);
        Toasts.Edited += r => OpenViewer(r, annotate: true);
        Toasts.Pinned += r => _ = PinAsync(r);
        Toasts.Lookup = FindSnipAsync;
        History = new SnipHistory(Log, () => Settings.ResolvedSaveFolder(AppPaths.Pictures), () => Settings.DeleteToRecycleBin, Settings.HistoryLimit);
        History.SweepOrphanThumbs();
        // Drops the rows whose file went while the app was not running, so they are gone before Recent first opens.
        _ = History.ProbeAsync();
        // A lower cap prunes at once rather than at the next snip, so the thumbnails it frees go now.
        SettingsChanged += () => RunOnUi(() => History.ApplyLimit(Settings.HistoryLimit));
        Output.Completed += r =>
        {
            LastResult = r;
            // One thumbnail per snip, shared by the toast and the history flyout. It is encoded on the thread pool, so
            // the toast waits for the file rather than the UI thread waiting for the encode.
            Task<string?> thumb = History.Add(r);
            if (Settings.AfterSelect == "edit") OpenViewer(r, annotate: true);
            else if (Settings.ShowToast) Toasts.Show(r, thumb);
        };
        Session = new SnipSession(Grabber, Output, () => Settings, Log, () => PrimaryMonitor) { HideOwnWindows = HideOwnWindowsForSnip, Divert = DivertSnip };
        // On Idle rather than Output.Completed, so a cancelled snip also releases its frames.
        Session.Idle += () => ReclaimMemory("memory after snip");   // and, a minute later, the idle release
        // Escape is a hotkey only while a countdown runs (cancelCountdown), or while the snip screen is up without the
        // keyboard (escapeSnip), which otherwise could not be dismissed from the keyboard.
        Hook = new KeyboardHook(Log)
        {
            Swallow = true,
            IsActive = b => b.Action switch { "cancelCountdown" => Session.CountingDown, "escapeSnip" => Session.OverlayWithoutKeyboard, _ => true },
        };
        Hook.Pressed += b => DispatchHotkey(b.Action);
        ApplyBindings();
        Hook.Install();
        SettingsChanged += ApplyBindings;

        _messages = new MessageWindow(Log);
        _messages.DisplayChanged += OnDisplayChanged;
        // Both re-arm the keyboard hook: Windows can silently drop a low-level hook across sleep or the secure desktop.
        _messages.PowerChanged += awake => { if (awake) Hook?.Rearm(); };
        _messages.SessionLockChanged += locked => { if (!locked) Hook?.Rearm(); };
        // Idle display-off leaves the machine awake, so neither of the above fires for it. On the way back the hook is
        // re-armed and the next grab enumerates the displays afresh, since a monitor can come back reconfigured.
        _messages.DisplayPowerChanged += on =>
        {
            Log.Info(on ? "displays on" : "displays off");
            if (on) { Hook?.Rearm(); Grabber.DisplaysChanged(); }
        };
        _messages.SessionEnding += OnSessionEnding;
        // Only an installer's close keeps the restart registration (see RegisterRestart); a shutdown that is called
        // off puts it back.
        _messages.SessionEndQueried += closeApp => { if (!closeApp) UnregisterRestart(); };
        _messages.SessionEndCancelled += RegisterRestart;
        BuildTray();
        Toasts.Fallback = (t, x) => _tray?.Balloon(t, x);
        Session.Failed += m => { Log.Warn("snip failed: " + m); _tray?.Balloon("Snip failed", m); };
        _hostPipe = HostPipe.Serve(c => RunOnUi(() => RunCommand(c)), Log);
        RegisterRestart();
        Autostart.Log = Log;
        // Autostart.Apply itself does nothing in the debug build.
        Autostart.Apply(Settings.StartWithWindows, AppPaths.ExePath);
        bool autostartApplied = Settings.StartWithWindows;
        // SettingsChanged fires on every settings edit, so apply only when this value changes.
        SettingsChanged += () =>
        {
            if (Settings.StartWithWindows == autostartApplied) return;
            autostartApplied = Settings.StartWithWindows;
            Autostart.Apply(autostartApplied, AppPaths.ExePath);
        };

        _ = Task.Run(() =>
        {
            try { PublishOutputs(Grabber.Outputs()); }
            catch (Exception e) { Log.Warn("monitors: " + e.Message); }
        });
        // A few seconds in, once startup's own compiling has settled: the runtime starts counting calls only then.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            try { Grabber.WarmCpuTonemap(); }
            catch (Exception e) { Log.Warn("tonemap warm-up: " + e.Message); }
        });
        if (Command != null) RunCommand(Command);

        // A toast click can launch the app fresh. The activation is reported as AppNotification only once the COM
        // activator is registered, so registration is forced first on that path; an ordinary start still defers it.
        try
        {
            if (CommandLine.IsToastActivation(Environment.GetCommandLineArgs())) Toasts.EnsureRegistered();
            AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation?.Kind == ExtendedActivationKind.AppNotification)
            {
                Toasts.EnsureRegistered();
                Log.Debug("launched from a toast notification");
                // The click's arguments carry the snip's path; without one, open the newest snip.
                // Data is typed object, and under Native AOT it can come back as a plain WinRT object rather than the
                // projected class (see Interop.Presenters), so the Kind above decides and the object is wrapped again.
                AppNotificationActivatedEventArgs? clicked = activation.Data as AppNotificationActivatedEventArgs
                    ?? (activation.Data is WinRT.IWinRTObject data ? AppNotificationActivatedEventArgs.FromAbi(data.NativeObject.ThisPtr) : null);
                if (clicked != null && clicked.Arguments.ContainsKey("path")) Toasts.Activate(clicked.Arguments);
                else OpenLastSnip();
            }
        }
        catch (Exception ex) { Log.Warn("toast activation: " + ex.Message); }
    }

    /// <summary>Set while a delayed refresh is pending, so a burst of WM_DISPLAYCHANGE enumerates once.</summary>
    private int _displayRefreshPending;

    /// <summary>
    /// The next grab re-enumerates immediately (<see cref="FrameGrabber.DisplaysChanged"/>); the rest of the app gets
    /// the new layout a second later, once Windows has settled.
    /// </summary>
    private void OnDisplayChanged()
    {
        Log.Debug("display change");
        Grabber.DisplaysChanged();
        CloseSnipScreenIfDisplaysChanged();
        if (Interlocked.Exchange(ref _displayRefreshPending, 1) == 1) return;
        _ = Task.Run(() =>
        {
            Thread.Sleep(1000);
            Volatile.Write(ref _displayRefreshPending, 0);
            try
            {
                Grabber.RefreshOutputs();
                PublishOutputs(Grabber.Outputs());
                // Asked again once Windows has settled: the first message can arrive before the new layout is in place.
                RunOnUi(CloseSnipScreenIfDisplaysChanged);
            }
            catch (Exception e) { Log.Warn("display change refresh: " + e.Message); }
        });
    }

    /// <summary>Closes an open snip screen whose monitors no longer match the desktop (<see cref="SnipSession.DisplaysChanged"/>).
    /// UI thread.</summary>
    private void CloseSnipScreenIfDisplaysChanged()
    {
        try { Session.DisplaysChanged(Native.Monitors().Select(m => m.Bounds).ToList()); }
        catch (Exception e) { Log.Warn("display change: the snip screen was not checked: " + e.Message); }
    }

    /// <summary>
    /// Publishes a fresh output list on the UI thread, where its readers run; <see cref="PrimaryMonitor"/> is a
    /// multi-field struct that must not be written from a pool thread.
    /// </summary>
    private void PublishOutputs(List<OutputInfo> outputs)
    {
        if (outputs.Count == 0) return;   // the enumeration found nothing: keep what we knew
        RunOnUi(() =>
        {
            KnownOutputs = outputs;
            OutputInfo? primary = outputs.FirstOrDefault(x => x.Left == 0 && x.Top == 0) ?? outputs.FirstOrDefault();
            if (primary != null) PrimaryMonitor = primary.Bounds;
        });
    }

    private void RunCommand(StartupCommand c)
    {
        if (c.OpenSettings) ShowSettings();
        if (c.OpenHistory) ToggleFlyout();
        if (c.Mode != null) StartSnip(c.Mode.Value, c.Delay ?? Settings.DefaultDelay);
    }

    /// <summary>Hides the toast card and the Recent flyout before a snip captures the screen (<see cref="SnipSession.HideOwnWindows"/>).</summary>
    private bool HideOwnWindowsForSnip()
    {
        bool hid = false;
        try { hid |= Toasts.HideForSnip(); } catch (Exception e) { Log.Warn("hide card for snip: " + e.Message); }
        if (_flyout is { } flyout)
        {
            try { flyout.AppWindow.Hide(); flyout.Dismiss(); hid = true; }
            catch (Exception e) { Log.Warn("hide flyout for snip: " + e.Message); }
        }
        return hid;
    }

    /// <summary>The single path every snip starts through, so <see cref="LastMode"/> is always recorded.</summary>
    private void StartSnip(SnipMode mode, int delay)
    {
        LastMode = mode;
        _ = Session.Run(mode, delay);
    }

    /// <summary>Snip from a menu or the mode bar, after a short wait for the menu and flyout to close. The timer is a
    /// field because an unreferenced DispatcherQueueTimer can be collected before it ticks.</summary>
    public void Snip(SnipMode mode, int? delay = null)
    {
        if (_snipDelay == null)
        {
            _snipDelay = Ui.CreateTimer();
            _snipDelay.Interval = TimeSpan.FromMilliseconds(350);
            _snipDelay.IsRepeating = false;
            _snipDelay.Tick += OnSnipDelayTick;   // once: the timer and the app live as long as each other
        }
        _snipDelay.Stop();
        _pendingSnip = (mode, delay ?? Settings.DefaultDelay);
        _snipDelay.Start();
    }

    private void OnSnipDelayTick(DispatcherQueueTimer timer, object args)
    {
        timer.Stop();
        if (_pendingSnip is { } pending) StartSnip(pending.Mode, pending.Delay);
        _pendingSnip = null;
    }

    /// <summary>Logs one timed operation (hotkey to overlay, window open, save) at Debug level. Not for per-frame
    /// use.</summary>
    public void Timing(string label, Stopwatch sw) => Log.Debug($"{label} in {sw.ElapsedMilliseconds} ms");

    /// <summary>
    /// Swaps the Settings preview's frame for its compressed copy, with the idle frame release and when Settings
    /// closes; Settings decodes it again when it next renders the preview. Pool thread: the first pack encodes.
    /// </summary>
    public void PackPreviewFrame()
    {
        if (PreviewFrame is not { } preview) return;
        try
        {
            long packed = preview.Pack();
            Log.Debug($"settings preview frame packed: {preview.Width}x{preview.Height}, {packed / 1024} KB");
        }
        catch (Exception e) { Log.Warn("settings preview frame not packed: " + e.Message); }
    }

    /// <summary>Reclaims memory a second after a snip ends or an editor closes (<see cref="MemoryReclaimer.Reclaim"/>),
    /// logging where it landed under <paramref name="label"/>.</summary>
    public void ReclaimMemory(string label) => _memory.Reclaim(label);

    /// <summary>Whether any of the app's windows is open or a snip is under way, read from the idle release's thread:
    /// each is a reference or count the UI thread sets, and a stale read only delays a trim to the next release.</summary>
    private bool AnyWindowOpen()
        => Session?.Busy == true || Volatile.Read(ref _settingsWindow) != null || Volatile.Read(ref _flyout) != null
           || _viewers.Count > 0 || _pins.Count > 0 || Toasts?.HasCard == true;

    /// <summary>Tray "Open last snip": the newest history row, which survives a restart and reflects saved edits,
    /// falling back to the last in-memory result.</summary>
    public async void OpenLastSnip()
    {
        try
        {
            HistoryItem? newest = History.Items.FirstOrDefault(i => !i.Unreachable);
            // ToResult may decode the saved file, so run it off the UI thread.
            CaptureResult? r = (newest != null ? await Task.Run(() => History.ToResult(newest)) : null) ?? LastResult;
            if (r != null) OpenViewer(r);
        }
        catch (Exception e) { Log.Warn("open last snip: " + e.Message); }
    }

    /// <summary>The snip a notification names by its saved path, decoded off the UI thread. Null when no row has it.</summary>
    private async Task<CaptureResult?> FindSnipAsync(string path)
    {
        HistoryItem? item = History.Items.FirstOrDefault(i => string.Equals(i.Entry.Path, path, StringComparison.OrdinalIgnoreCase));
        return item == null ? null : await Task.Run(() => History.ToResult(item));
    }

    /// <summary>The tray's "Open Screenshots folder" and the flyout's folder button. The path is validated before it is
    /// created, since a hand-edited SaveFolder could name anything.</summary>
    public void OpenSaveFolder()
    {
        string? f = Settings.SafeSaveFolder(AppPaths.Pictures);
        if (f == null) { Log.Warn("open folder refused: " + Core.Config.PathGuard.Describe(Settings.ResolvedSaveFolder(AppPaths.Pictures))); return; }
        try { Directory.CreateDirectory(f); }
        catch (Exception ex) { Log.Warn($"open folder '{f}': {ex.Message}"); return; }
        Shell.OpenFolder(f, Log);
    }

    /// <summary>Opens an editor on one snip. Several may be open; each reference is dropped when its window
    /// closes.</summary>
    public void OpenViewer(CaptureResult r, bool annotate = false)
    {
        // One editor per snip, so two cannot save over each other.
        if (_viewers.FirstOrDefault(v => v.Shows(r)) is { } open) { Present(open, "editor"); return; }
        var sw = Stopwatch.StartNew();
        var win = new Viewer.ViewerWindow(r, annotate);
        _viewers.Add(win);
        TimeFirstActivation(win, "editor opened", sw);
        win.WhenClosed(() => _viewers.Remove(win));
        Present(win, "editor");
    }

    /// <summary>Shows a top-level window this process opened or is re-showing, on top with the keyboard: restored if
    /// minimized (Activate shows a minimized window but leaves it minimized), activated, and brought to the front
    /// (<see cref="BringToFront"/>).</summary>
    private void Present(Window window, string what)
    {
        if (Interop.Presenters.Overlapped(window.AppWindow) is { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } p) p.Restore();
        window.Activate();
        BringToFront(WinRT.Interop.WindowNative.GetWindowHandle(window), what);
    }

    /// <summary>Logs <paramref name="label"/> with the time since <paramref name="sw"/> started, once, on the window's
    /// first activation. Activated can fire twice before the first call returns, hence the flag;
    /// <see cref="WindowLifetime.WhenActivated"/> drops the handler when the window closes.</summary>
    private void TimeFirstActivation(Window window, string label, Stopwatch sw)
    {
        bool logged = false;
        window.WhenActivated(_ =>
        {
            if (logged) return;
            logged = true;
            Timing(label, sw);
        });
    }

    /// <summary>How long after a window is brought forward a foreground taken from it without any input is taken
    /// back.</summary>
    private static readonly TimeSpan ReclaimForegroundAfter = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Puts a window this process just opened or re-activated on top with the keyboard. <see cref="Window.Activate"/>
    /// alone is refused by the foreground lock whenever this process does not own the foreground, and it does not
    /// when the editor is opened from a Windows notification: the click lands in the shell, the activation reaches
    /// this process on a pool thread and is queued to the UI thread, and by the time the window exists the
    /// foreground right the activation carried has lapsed, so the editor opened behind the active app.
    /// <see cref="Win32.ForceForeground"/> takes the foreground regardless. The notification's own flyout can then
    /// hand the foreground back to the app it came from as it closes, so once, a moment later, a foreground lost
    /// with no keyboard or mouse input since is taken back; a user who clicked elsewhere meanwhile keeps their choice.
    /// </summary>
    private void BringToFront(IntPtr hwnd, string what)
    {
        if (User32.GetForegroundWindow() == hwnd) Log.Debug($"{what}: Activate took the foreground");
        else Log.Debug($"{what}: Activate was refused the foreground; forcing it");
        Win32.ForceForeground(hwnd, Log);
        // Read after forcing, whose second try sends a no-op input of its own that is not the user's.
        uint inputAt = Win32.LastInputTick();
        if (User32.GetForegroundWindow() != hwnd) Log.Info($"{what}: not in the foreground after taking it");
        DispatcherQueueTimer timer = Ui.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = ReclaimForegroundAfter;
        // Holds only the handle, not the window, so a window closed meanwhile is not kept alive; the handler detaches
        // itself, since a stopped timer still holds its Tick.
        void Tick(DispatcherQueueTimer t, object _)
        {
            t.Stop();
            t.Tick -= Tick;
            if (!User32.IsWindow(hwnd) || User32.GetForegroundWindow() == hwnd || Win32.LastInputTick() != inputAt) return;
            Log.Info($"{what}: the foreground went elsewhere with no input; taking it back");
            Win32.ForceForeground(hwnd, Log);
        }
        timer.Tick += Tick;
        timer.Start();
    }

    /// <summary>Opens the settings window, or brings the open one to the front.</summary>
    public void ShowSettings()
    {
        if (_settingsWindow is { } open) { Present(open, "settings"); return; }
        var sw = Stopwatch.StartNew();
        var win = new SettingsWindow();
        _settingsWindow = win;
        TimeFirstActivation(win, "settings opened", sw);
        win.WhenClosed(() => { if (_settingsWindow == win) _settingsWindow = null; _memory.ReleaseWhenIdle(); });
        // Present rather than Activate alone: a bare relaunch forwarded from a second instance opens Settings here
        // after the foreground right that launch carried has lapsed.
        Present(win, "settings");
    }

    /// <summary>Opens the Recent snips flyout, or closes the open one.</summary>
    public void ToggleFlyout()
    {
        // The flyout occupies the toast card's corner and lists the same snip, so the card is dismissed.
        Toasts?.Dismiss();
        if (_flyout != null) { _flyout.Dismiss(); return; }
        var sw = Stopwatch.StartNew();
        var flyout = new Tray.HistoryFlyout();
        _flyout = flyout;
        TimeFirstActivation(flyout, "flyout opened", sw);
        flyout.WhenClosed(() => { if (_flyout == flyout) _flyout = null; _memory.ReleaseWhenIdle(); });
        flyout.Open();
    }

    public void ApplyBindings()
    {
        List<HotkeyBinding> bindings = Settings.Bindings();
        bindings.Add(new HotkeyBinding(Chord.Parse("Escape"), "cancelCountdown"));
        bindings.Add(new HotkeyBinding(Chord.Parse("Escape"), "escapeSnip"));
        Hook.SetBindings(bindings);
    }

    /// <summary>Hands a hotkey from the hook thread to the UI thread.</summary>
    private void DispatchHotkey(string action)
    {
        if (!Ui.TryEnqueue(() => OnHotkey(action))) Log.Warn($"hotkey {action}: the UI thread's queue refused it");
    }

    private void OnHotkey(string action)
    {
        // The mode actions are named as SnipModes names them (SnipSettings.Bindings). TryParse also takes spellings no
        // binding uses ("rectangle", "fullscreen", "freeform"), and none of the other actions.
        if (SnipModes.TryParse(action, out SnipMode mode)) { StartSnip(mode, Settings.DefaultDelay); return; }
        switch (action)
        {
            case "history": ToggleFlyout(); break;
            case "cancelCountdown": Session.CancelCountdown(); break;
            case "escapeSnip": Session.EscapeOverlay(); break;
        }
    }

    private const int RestartNoCrash = 1, RestartNoHang = 2, RestartNoReboot = 8;
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, int flags);
    [LibraryImport("kernel32.dll")]
    private static partial int UnregisterApplicationRestart();

    /// <summary>
    /// Asks Windows to start the app again when an installer's Restart Manager closes it for an update, with
    /// <see cref="Autostart.BackgroundSwitch"/> so the restart comes back to the tray instead of opening Settings. Not
    /// after a crash or a hang, and not after a reboot, where "Start with Windows" alone decides.
    /// </summary>
    private void RegisterRestart()
    {
        int hr = RegisterApplicationRestart(Autostart.BackgroundSwitch, RestartNoCrash | RestartNoHang | RestartNoReboot);
        if (hr != 0) Log.Warn($"restart after update not registered: 0x{hr:X8}");
    }

    /// <summary>
    /// Withdraws <see cref="RegisterRestart"/> when the whole session is ending. RESTART_NO_REBOOT covers an update
    /// reboot, but not necessarily Windows' "restart apps after signing in", which relaunches registered apps at the
    /// next sign-in and would start the app even with "Start with Windows" off.
    /// </summary>
    private void UnregisterRestart()
    {
        int hr = UnregisterApplicationRestart();
        if (hr != 0) Log.Warn($"restart after update not withdrawn: 0x{hr:X8}");
    }

    /// <summary>
    /// Windows is signing out, shutting down or closing the app for an update (<paramref name="closeApp"/>). Pending
    /// settings are written and the hook and tray icon are released before the handler returns, since the process can
    /// be terminated straight after. The rest of <see cref="Quit"/> is posted rather than run here, because it destroys
    /// the message window whose window procedure this is; a Restart Manager close expects the app to exit on its own.
    /// Only that close keeps the restart registration.
    /// </summary>
    private void OnSessionEnding(bool closeApp)
    {
        Log.Info(closeApp ? "the app is being closed for an update" : "the Windows session is ending");
        if (!closeApp) UnregisterRestart();
        FlushSettings(wait: true);
        History?.FlushWrites(HistoryFlushBudget);
        _hostPipe?.Dispose(); _tray?.Dispose(); Hook?.Dispose();
        _hostPipe = null; _tray = null;
        RunOnUi(Quit);
    }

    /// <summary>How long Quit and the end of the session give history.json's writes in flight.</summary>
    private static readonly TimeSpan HistoryFlushBudget = TimeSpan.FromSeconds(2);

    /// <summary>Tears everything down and ends the message loop. WinUI has no OnExit, so the tray's Quit calls this.</summary>
    public void Quit()
    {
        Log.Debug("exit");
        FlushSettings(wait: true);
        History?.FlushWrites(HistoryFlushBudget);
        _hostPipe?.Dispose(); _tray?.Dispose(); _messages?.Dispose();
        Hook?.Dispose(); Grabber?.Dispose(); Toasts?.Dispose();
        Exit();
    }
}
