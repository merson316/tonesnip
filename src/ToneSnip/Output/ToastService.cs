using ToneSnip.App.Capture;
using ToneSnip.App.Interop;
using ToneSnip.Core.Diagnostics;
using ToneSnip.Core.Output;
using Shell = ToneSnip.Windows.Shell;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace ToneSnip.App.Output;

/// <summary>
/// The notification a finished snip shows, in the style <c>Settings.Notification</c> names:
/// <list type="bullet">
/// <item><b>"tonesnip"</b> (the default): <see cref="ToastWindow"/>, the app's own card above the tray, with no
/// registration.</item>
/// <item><b>"windows"</b>: a Windows App SDK app notification with an inline thumbnail, falling back to a tray balloon
/// through <see cref="Fallback"/>.</item>
/// </list>
/// Registration is lazy, on the first Windows-style <see cref="Show"/>, to keep AppNotificationManager off the
/// cold-start path.
/// <para>Both styles keep the last <see cref="Keep"/> results alive (see <see cref="Retain"/>) so a notification can
/// still act on its snip.</para>
/// </summary>
public sealed class ToastService : IDisposable
{
    private const int Keep = 3;
    private readonly ILog _log;
    private readonly DispatcherQueue _ui;
    private readonly object _lock = new();
    private readonly Dictionary<string, CaptureResult> _recent = new();
    private readonly Queue<string> _order = new();
    private bool _registered;
    /// <summary>The card on screen, or null; a newer snip re-binds it rather than adding a second.</summary>
    private ToastWindow? _card;
    /// <summary>True while an in-app card is up or on its way out.</summary>
    public bool HasCard => Volatile.Read(ref _card) != null;
    /// <summary>The notifications waiting their turn, oldest first (see <see cref="Pump"/>): one queue, so they show in
    /// the order they were asked for, a later snip's thumbnail written first included. UI thread.</summary>
    private readonly Queue<Pending> _queue = new();
    /// <summary>Whether <see cref="Pump"/> is running or posted.</summary>
    private bool _pumping;
    /// <summary>When the next waiting card may replace the one just shown.</summary>
    private DateTime _nextCardAt;
    public event Action<CaptureResult>? Opened;
    public event Action<CaptureResult>? Edited;
    public event Action<CaptureResult>? Pinned;
    public Action<string, string>? Fallback { get; set; }
    /// <summary>Finds a snip by its saved path, for a notification whose result is no longer held (an earlier run, or
    /// older than <see cref="Keep"/>). Called on the UI thread.</summary>
    public Func<string, Task<CaptureResult?>>? Lookup { get; set; }

    public ToastService(ILog log)
    {
        _log = log;
        _ui = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>
    /// Shows a finished snip's notification once its thumbnail is written, or after <see cref="ThumbWait"/> without
    /// the picture, in its turn behind any shown before it. UI thread.
    /// </summary>
    /// <param name="thumb"><c>SnipHistory.Add</c>'s write: the thumbnail's path, or null when there is none to show.</param>
    public void Show(CaptureResult r, Task<string?> thumb) => Enqueue(new Pending(ThumbWithin(thumb), IsCardStyle, path =>
    {
        // Retained first, for both styles, so it does not depend on a registration that can throw.
        string id = Retain(r);
        if (IsCardStyle()) ShowCard(r, path);
        else ShowWindowsToast(r, id, path);
    }));

    private static bool IsCardStyle() => !string.Equals(App.Current.Settings.Notification, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>The longest a toast waits for its thumbnail. The encode normally takes tens of milliseconds; a disk that
    /// stalls must not hold this toast, and every toast queued behind it, back for as long as it stalls.</summary>
    private static readonly TimeSpan ThumbWait = TimeSpan.FromSeconds(2);

    /// <summary>The thumbnail's path within <see cref="ThumbWait"/>, or null after it. Whether to show at all: false
    /// when the write threw (logged), which drops the toast. Never faults.</summary>
    private async Task<(bool Show, string? Path)> ThumbWithin(Task<string?> thumb)
    {
        // WaitAsync rather than WhenAny with Task.Delay, whose timer would run on after the thumbnail is in.
        // SuppressThrowing covers the timeout and a failed thumbnail alike; they are told apart below.
        await ((Task)thumb).WaitAsync(ThumbWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        if (thumb.IsCompletedSuccessfully) return (true, thumb.Result);
        if (thumb.IsCompleted) { _log.Warn("toast: " + thumb.Exception?.GetBaseException().Message); return (false, null); }
        _log.Warn($"toast: the thumbnail was not written within {ThumbWait.TotalSeconds:0} s; shown without it");
        return (true, null);
    }

    /// <summary>One notification waiting in <see cref="_queue"/>.</summary>
    /// <param name="Thumb">Its thumbnail (see <see cref="ThumbWithin"/>); already complete for a notice.</param>
    /// <param name="IsCard">Whether it shows as the card, which waits for the snip to end and the card before to be
    /// read. Asked when its thumbnail is in, as the style setting can change meanwhile.</param>
    /// <param name="Run">Shows it, with the thumbnail's path.</param>
    private sealed record Pending(Task<(bool Show, string? Path)> Thumb, Func<bool> IsCard, Action<string?> Run)
    {
        /// <summary>Its thumbnail is in, so only the session or the card before holds it back.</summary>
        public bool Ready => Thumb.IsCompleted;
    }

    /// <summary>Keeps <paramref name="r"/> under a fresh id, compacts the results already held, and drops any beyond
    /// <see cref="Keep"/>.</summary>
    private string Retain(CaptureResult r)
    {
        string id = Guid.NewGuid().ToString("N");
        lock (_lock)
        {
            foreach (CaptureResult old in _recent.Values) old.Compact();
            _recent[id] = r; _order.Enqueue(id);
            while (_order.Count > Keep) _recent.Remove(_order.Dequeue());
        }
        return id;
    }

    private void ShowWindowsToast(CaptureResult r, string id, string? thumbPath)
    {
        SnipNotice notice = NoticeFor(r);
        string title = notice.Title, text = notice.Detail;
        try
        {
            EnsureRegistered();
            var builder = new AppNotificationBuilder().AddArgument("open", id).AddText(title).AddText(text);
            // A path only once its file is written (SnipHistory.Add), so no File.Exists here on the UI thread.
            if (thumbPath != null) builder.SetInlineImage(new Uri(thumbPath));
            // The body click carries "open"; each button carries "action" and "id". All carry the saved path, which a
            // click can still act on once the id is no longer held.
            AppNotificationButton Button(string label, string action)
            {
                var b = new AppNotificationButton(label).AddArgument("action", action).AddArgument("id", id);
                return r.SavedPath != null ? b.AddArgument("path", r.SavedPath) : b;
            }
            if (r.SavedPath != null) builder.AddArgument("path", r.SavedPath);
            builder.AddButton(Button("Open", "open"));
            if (r.SavedPath != null) builder.AddButton(Button("Show in folder", "folder"));
            builder.AddButton(Button("Edit", "edit"));
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception e)
        {
            _log.Warn("toast: " + e.Message);
            Fallback?.Invoke(title, text);
        }
    }

    // ----- the ToneSnip card ------------------------------------------------------------------------------------------

    /// <summary>How long a card shown from the queue stays before the next waiting one re-binds it, so each can be
    /// read. Shorter than the card's own dwell.</summary>
    private static readonly TimeSpan NextCardGap = TimeSpan.FromSeconds(3);

    private void Enqueue(Pending pending)
    {
        _queue.Enqueue(pending);
        if (_pumping) return;
        _pumping = true;
        // Posted, so the caller (Output.Completed, a Copy text) finishes first.
        if (!_ui.TryEnqueue(() => _ = Pump())) _ = Pump();
    }

    /// <summary>
    /// Shows the queue's notifications in order, on the UI thread. Each waits for its thumbnail; a card also waits for
    /// the snip session to go idle (<c>Output.Completed</c> and <c>Divert</c> are raised inside <c>SnipSession.Run</c>,
    /// and the card must not be in the next grab) and, behind another card, for <see cref="NextCardGap"/>. Ends when the
    /// queue is empty.
    /// </summary>
    private async Task Pump()
    {
        try
        {
            while (_queue.TryPeek(out Pending? next))
            {
                (bool show, string? path) = await next.Thumb;
                bool card = next.IsCard();
                if (card)
                {
                    // App.Session is null in the harness side modes, which build the card themselves. A snip may start
                    // again while this waits, so every wait goes round the loop and checks afresh.
                    if (App.Current.Session is { Busy: true } session) { await session.WhenIdle(); continue; }
                    TimeSpan gap = _nextCardAt - DateTime.UtcNow;
                    if (gap > TimeSpan.Zero) { await Task.Delay(gap); continue; }   // the one before is still being read
                }
                // HideForSnip or Dismiss may have dropped it meanwhile.
                if (!_queue.TryPeek(out Pending? head) || !ReferenceEquals(head, next)) continue;
                _queue.Dequeue();
                if (!show) continue;
                try { next.Run(path); }
                catch (Exception e) { _log.Warn("toast: " + e.Message); }
                if (card && _queue.TryPeek(out Pending? after) && after.Ready) _nextCardAt = DateTime.UtcNow + NextCardGap;
            }
        }
        finally { _pumping = false; }
    }

    /// <summary>Drops the cards that are only waiting for their turn on screen; one still waiting for its thumbnail, and
    /// any behind it, stay queued, as does a Windows notification about to be raised.</summary>
    private void DropReady()
    {
        while (_queue.TryPeek(out Pending? p) && p.Ready && p.IsCard()) _queue.Dequeue();
    }

    /// <summary>Re-binds the card on screen (restarting its dwell), or builds a new one if none is up or the current
    /// one is already fading out to close.</summary>
    private void ShowCard(CaptureResult r, string? thumbPath)
    {
        try { Card().Bind(r, thumbPath); }
        catch (Exception e)
        {
            _card = null;
            _log.Warn("toast card: " + e.Message);
            SnipNotice notice = NoticeFor(r);
            Fallback?.Invoke(notice.Title, notice.Detail);
        }
    }

    /// <summary>The card on screen, or a new one.</summary>
    private ToastWindow Card()
    {
        if (_card is { IsDismissing: false } live) return live;
        var card = new ToastWindow(_log, x => Opened?.Invoke(x), x => Edited?.Invoke(x), x => Pinned?.Invoke(x));
        _card = card;
        card.WhenClosed(() => { if (_card == card) _card = null; });
        return card;
    }

    /// <summary>
    /// A short notice with no snip behind it, such as "Text copied": on the card with a glyph in the picture slot and no
    /// links, or as a tray balloon in the Windows style (an app notification would need the registration for one line).
    /// Shown once no snip is running, as a snip's card is. UI thread.
    /// </summary>
    public void ShowNotice(string title, string detail, string glyph)
    {
        if (!IsCardStyle()) { Fallback?.Invoke(title, detail); return; }
        Enqueue(new Pending(Task.FromResult((true, (string?)null)), () => true, _ =>
        {
            try { Card().BindNotice(title, detail, glyph); }
            catch (Exception e)
            {
                _card = null;
                _log.Warn("toast card: " + e.Message);
                Fallback?.Invoke(title, detail);
            }
        }));
    }

    internal static SnipNotice NoticeFor(CaptureResult r) => SnipNotice.For(r.SavedPath, r.SaveAttempted, r.CopyAttempted, r.Copied);

    /// <summary>Hides the card immediately, without fading, so it is not captured. True when one was on
    /// screen.</summary>
    public bool HideForSnip()
    {
        DropReady();
        if (_card is not { IsDismissing: false } card) return false;
        card.HideNow();
        return true;
    }

    /// <summary>Takes the card down, if one is up (for example when the Recent flyout opens in the same
    /// corner).</summary>
    public void Dismiss()
    {
        DropReady();
        _card?.Dismiss();
    }

    /// <summary>
    /// Subscribes NotificationInvoked and registers, once. A packaged process must call the parameterless
    /// <c>Register()</c> (identity comes from the manifest); <c>Register(displayName, iconUri)</c> is for unpackaged
    /// apps and throws in the MSIX build.
    /// <para>Normally lazy, but <c>App.OnLaunched</c> calls it first for a toast-click launch, because the activation is
    /// delivered through the COM activator this installs.</para>
    /// </summary>
    internal void EnsureRegistered()
    {
        if (_registered) return;
        _registered = true;   // set first: a failed Register should not be retried on every snip
        AppNotificationManager.Default.NotificationInvoked += OnInvoked;
#if TONESNIP_HARNESS
        // The debug build registers nothing: the unpackaged registration is keyed on the display name, so it could
        // overwrite the installed app's and route its toast clicks here. The Windows style falls back to the balloon.
        _log.Debug("toast: no AppNotification registration in the debug build; the Windows style falls back to the tray balloon");
#else
        if (Autostart.IsPackaged) { AppNotificationManager.Default.Register(); return; }
        string icon = Path.Combine(AppPaths.Dir, "icon.ico");
        // Unpackaged: pass the display name and the extracted icon; without the icon, register without one.
        if (File.Exists(icon)) AppNotificationManager.Default.Register("ToneSnip", new Uri(icon));
        else AppNotificationManager.Default.Register();
#endif
    }

    /// <summary>Raised on a background thread.</summary>
    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args) => Activate(args.Arguments);

    /// <summary>Handles a notification click, from <see cref="OnInvoked"/> or a toast-click launch. A body click (only
    /// "open") means action "open". A result still held is used directly; otherwise the saved path is revealed or looked
    /// up in history. Any thread.</summary>
    internal void Activate(IDictionary<string, string> arguments)
    {
        string action = arguments.TryGetValue("action", out string? a) && a != null ? a : "open";
        arguments.TryGetValue("path", out string? path);
        if (!arguments.TryGetValue("id", out string? id) || id == null) arguments.TryGetValue("open", out id);
        CaptureResult? r = null;
        if (id != null) lock (_lock) _recent.TryGetValue(id, out r);
        if (r == null)
        {
            if (string.IsNullOrEmpty(path)) { _log.Debug("toast: clicked, but its snip is no longer held and it names no file"); return; }
            _ui.TryEnqueue(async () =>
            {
                try
                {
                    if (action == "folder") { Shell.Reveal(path, _log); return; }
                    if (Lookup == null || await Lookup(path) is not { } found) { _log.Debug("toast: clicked, but its snip is no longer in the history: " + path); return; }
                    if (action == "edit") Edited?.Invoke(found); else Opened?.Invoke(found);
                }
                catch (Exception e) { _log.Warn("toast click: " + e.Message); }
            });
            return;
        }
        switch (action)
        {
            case "folder":
                if (r.SavedPath != null) _ui.TryEnqueue(() => Shell.Reveal(r.SavedPath, _log));
                break;
            case "edit":
                _ui.TryEnqueue(() => Edited?.Invoke(r));
                break;
            default:
                _ui.TryEnqueue(() => Opened?.Invoke(r));
                break;
        }
    }

    /// <summary>Drops the queue and the card. Unregister() is deliberately not called, so an older toast still
    /// launches the app when clicked.</summary>
    public void Dispose()
    {
        _queue.Clear();
        _card?.Dismiss();
    }
}
