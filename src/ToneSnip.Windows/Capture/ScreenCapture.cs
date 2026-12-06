using System.Runtime.InteropServices;
using SharpGen.Runtime;
using ToneSnip.Core.Capture;
using ToneSnip.Core.Diagnostics;
using ToneSnip.Core.Hdr;
using ToneSnip.Windows.Display;
using ToneSnip.Windows.Interop;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Security.Authorization.AppCapabilityAccess;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using DxgiInterfaceAccess = Windows.Win32.System.WinRT.Direct3D11.IDirect3DDxgiInterfaceAccess;
using Windows.Win32.System.WinRT.Graphics.Capture;
using WinRT;

namespace ToneSnip.Windows.Capture;

/// <summary>Called once per output, on a worker thread, before its frame is read back: B8G8R8A8_UNorm for an SDR
/// output, R16G16B16A16_Float (scRGB) for an HDR one, in desktop orientation. Returns where the frame's rows go, or null
/// to take nothing (the caller then copies the output another way).</summary>
public delegate FrameSink? FrameConsumer(int output, int width, int height, Format format);

/// <summary>Takes <paramref name="rows"/> rows of a frame, from row <paramref name="top"/>, mapped at
/// <paramref name="data"/> with <paramref name="rowPitch"/> bytes a row. Runs with the graphics device locked, so it
/// should only copy them out.</summary>
public delegate void FrameRows(int top, int rows, IntPtr data, int rowPitch);

/// <summary>
/// Where a <see cref="FrameConsumer"/> wants its frame: <paramref name="Rows"/> is given it a band at a time, top to
/// bottom, every row once. <paramref name="Then"/>, the slower work on the copy (a tonemap), runs on the same thread
/// once the last band is read and the device is free for the other monitors.
/// </summary>
public sealed record FrameSink(FrameRows Rows, Action? Then = null);

/// <summary>Called instead of <see cref="FrameConsumer"/> for an HDR output whose frame was kept on the graphics card,
/// on a worker thread, with the device free. The consumer owns <paramref name="frame"/> from here on. Like
/// <see cref="FrameConsumer"/>, it may return slower work to run on the same thread.</summary>
public delegate Action? HdrFrameConsumer(int output, GpuHdrFrame frame);

/// <summary>
/// Takes one frame of every monitor through Windows.Graphics.Capture, on demand.
/// <para>
/// A capture session per snip rather than one kept open: little is held between snips, one device serves monitors on
/// any adapter, and it works with the displays asleep.
/// </para>
/// <para>
/// Not thread-safe across callers: one <see cref="Capture"/> at a time, which the grabber guarantees.
/// </para>
/// </summary>
public sealed class ScreenCapture(ILog log) : IDisposable
{
    /// <summary>The reason <see cref="Capture"/> gives for an output whose copy out of its frame began and did not
    /// finish in time. Its consumer may still be writing, so the caller must not fill that output's own buffers.</summary>
    public const string StillCopyingReason = "the frame copy did not finish";

    /// <summary>How long any one lock or copy in a capture may be waited for. Every wait is bounded so a WGC or driver
    /// call that never returns cannot block every later snip.</summary>
    private const int GateBudgetMs = 2000;

    /// <summary>Guards the D3D device and its immediate context: created, used, flushed and released under it.</summary>
    private readonly object _gate = new();
    /// <summary>Guards the monitor enumeration. Never held across a call into the capture system or the driver.</summary>
    private readonly object _displayGate = new();
    /// <summary>Guards the kept capture items. Held only to read or change the dictionary; items are created outside it.</summary>
    private readonly object _streamGate = new();
    private List<OutputHandle>? _displays;
    private ID3D11Device? _device;
    /// <summary>True while a graphics device is held, so an idle release has something to free.</summary>
    public bool HoldsDevice => Volatile.Read(ref _device) != null;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;
    /// <summary>The GPU tonemap shaders on <see cref="_device"/>, made on the first HDR frame kept on it. Under
    /// <see cref="_gate"/>.</summary>
    private GpuTonemapper? _tonemapper;
    /// <summary>The shaders could not be made on this device: its HDR frames take the CPU path until it is
    /// released. Under <see cref="_gate"/>.</summary>
    private bool _gpuFailed;
    private bool _accessAsked;

    /// <summary>False where Windows.Graphics.Capture is unavailable, such as some virtual machines and Remote Desktop
    /// sessions; every output then goes to GDI.</summary>
    public static bool Supported
    {
        get { try { return GraphicsCaptureSession.IsSupported(); } catch { return false; } }
    }

    /// <summary>The monitors, enumerated on first use and again after <see cref="Refresh"/>.</summary>
    public IReadOnlyList<OutputHandle> Outputs
    {
        get { lock (_displayGate) return _displays ??= Enumerate(); }
    }

    /// <summary>Enumerates the monitors again after a display change. The new list is built before the old one is
    /// replaced, so a failed enumeration leaves the old list in place.</summary>
    public void Refresh()
    {
        List<OutputHandle> fresh = Enumerate();
        lock (_displayGate) _displays = fresh;
        ReleaseStreams();   // monitor handles do not survive a display change
    }

    /// <summary>
    /// Re-reads each monitor's SDR white level, which the "SDR content brightness" slider changes without a display
    /// change. Cheap: one DisplayConfigGetDeviceInfo per monitor, on the target found at enumeration. A monitor with
    /// no target, or one whose target cannot be read, makes it a whole DisplayConfig query instead.
    /// </summary>
    public void RefreshWhiteLevels()
    {
        List<OutputHandle>? displays;
        lock (_displayGate) displays = _displays;
        if (displays == null) return;
        Span<float> nits = displays.Count <= 16 ? stackalloc float[displays.Count] : new float[displays.Count];
        for (int i = 0; i < displays.Count; i++)
        {
            if (displays[i].Target is not { } target || DisplayConfigInterop.SdrWhiteNits(target) is not { } white)
            {
                RefreshWhiteLevelsFromQuery();
                return;
            }
            nits[i] = white;
        }
        lock (_displayGate)
            for (int i = 0; i < displays.Count; i++) UpdateWhite(displays[i], nits[i]);
    }

    /// <summary><see cref="RefreshWhiteLevels"/> through a whole DisplayConfig query, matched by device name.</summary>
    private void RefreshWhiteLevelsFromQuery()
    {
        Dictionary<string, DisplayInfo> info;
        try { info = DisplayConfigInterop.Query(); }
        catch (Exception e) { log.Debug("DisplayConfig: " + e.Message); return; }
        lock (_displayGate)
        {
            if (_displays == null) return;
            foreach (OutputHandle o in _displays)
                if (info.TryGetValue(o.DeviceName, out DisplayInfo? d)) UpdateWhite(o, d.SdrWhiteNits);
        }
    }

    /// <summary>Takes a re-read white level, logging a change of half a nit or more. Under <see cref="_displayGate"/>.</summary>
    private void UpdateWhite(OutputHandle o, float nits)
    {
        if (Math.Abs(nits - o.SdrWhiteNits) < 0.5f) return;
        log.Info($"{o.DeviceName}: SDR white {o.SdrWhiteNits:F0} -> {nits:F0} nits");
        o.SdrWhiteNits = nits;
    }

    private List<OutputHandle> Enumerate()
    {
        Dictionary<string, DisplayInfo> info;
        try { info = DisplayConfigInterop.Query(); } catch (Exception e) { log.Warn("DisplayConfig: " + e.Message); info = new(); }
        List<OutputHandle> outputs = OutputEnumerator.Enumerate(info, log.Info);
        foreach (OutputHandle o in outputs) log.Debug($"output: {o}");
        return outputs;
    }

    /// <summary>
    /// One frame of each output in <paramref name="outputs"/>, in parallel, handed to <paramref name="consume"/>.
    /// Returns, per output, null when its frame was consumed, or why it was not, so the caller can copy it another way.
    /// An output still waiting when <paramref name="timeoutMs"/> runs out is abandoned and its consumer is not called
    /// afterwards, except for <see cref="StillCopyingReason"/>, whose consumer may still be running.
    /// <para>With <paramref name="hdr"/>, an HDR frame is copied into a texture kept on the graphics card and handed to
    /// it instead: nothing crosses the bus until the frame is read. Where the GPU path cannot be set up, the frame
    /// takes the <paramref name="consume"/> path as before.</para>
    /// <para><paramref name="cursor"/> draws the mouse pointer into the frames.</para>
    /// </summary>
    public string?[] Capture(IReadOnlyList<OutputHandle> outputs, FrameConsumer consume, int timeoutMs, HdrFrameConsumer? hdr = null, bool cursor = false)
        => Run(outputs.Count, timeoutMs, (i, device, context, winrt, state) =>
        {
            OutputHandle o = outputs[i];
            One(i, () => { Stream s = StreamFor(o); return (s, s.Size); }, (o.Width, o.Height), cursor, device, context, winrt, state, consume, hdr, timeoutMs);
        });

    /// <summary>
    /// One frame of a single window, captured on its own (CreateForWindow): the parts other windows cover included, and
    /// nothing of the desktop behind it. The frame is the window's size, an HDR frame (scRGB) when
    /// <paramref name="hdrFormat"/> and BGRA8 otherwise, handed over exactly as <see cref="Capture"/> hands over output
    /// 0; the returned reason says why nothing was, as there. A window that grew between its capture item being made
    /// and its first frame is captured again at its new size, once.
    /// </summary>
    public string? CaptureWindow(IntPtr window, bool hdrFormat, FrameConsumer consume, int timeoutMs, HdrFrameConsumer? hdr = null, bool cursor = false)
        => Run(1, timeoutMs, (i, device, context, winrt, state) =>
            One(i, () => { Stream s = WindowStreamFor(window, hdrFormat); return (s, s.Item.Size); }, null, cursor, device, context, winrt, state, consume, hdr, timeoutMs))[0];

    private delegate void CaptureBody(int index, ID3D11Device device, ID3D11DeviceContext context, IDirect3DDevice winrt, OutputState state);

    /// <summary>Runs <paramref name="count"/> captures in parallel on the shared device, waits for them within
    /// <paramref name="timeoutMs"/>, then flushes and trims the device; see <see cref="Capture"/> for what the reasons
    /// mean.</summary>
    private string?[] Run(int count, int timeoutMs, CaptureBody body)
    {
        var reasons = new string?[count];
        if (!Supported) { Array.Fill(reasons, "Windows.Graphics.Capture is not available"); return reasons; }
        ID3D11Device device; ID3D11DeviceContext context; IDirect3DDevice winrt;
        if (!Monitor.TryEnter(_gate, GateBudgetMs))
        {
            log.Warn($"capture: the graphics device was still busy after {GateBudgetMs} ms");
            Array.Fill(reasons, "the graphics device was busy");
            return reasons;
        }
        try { (device, context, winrt) = EnsureDeviceLocked(); }
        catch (Exception e)
        {
            // No hardware device (a VM, some Remote Desktop sessions): every output goes to GDI rather than the snip failing.
            Array.Fill(reasons, "no graphics device: " + e.Message);
            ReleaseDeviceLocked();
            return reasons;
        }
        finally { Monitor.Exit(_gate); }
        AskForBorderlessOnce();
        var states = new OutputState[count];
        var tasks = new Task[count];
        for (int i = 0; i < count; i++)
        {
            var state = states[i] = new OutputState();
            int index = i;
            tasks[i] = Task.Run(() => body(index, device, context, winrt, state));
        }
        try { Task.WaitAll(tasks, timeoutMs + 500); } catch (AggregateException) { }
        bool lost = false;
        for (int i = 0; i < count; i++)
        {
            OutputState state = states[i];
            lock (state)
            {
                if (!state.Done && state.Converting)
                {
                    // The copy had already begun: wait for it (bounded) rather than let the caller's fallback race it on
                    // the same buffer.
                    long deadline = Environment.TickCount64 + GateBudgetMs;
                    while (!state.Done && Environment.TickCount64 < deadline) Monitor.Wait(state, (int)Math.Max(1, deadline - Environment.TickCount64));
                }
                if (state.Done) { reasons[i] = state.Reason; lost |= state.DeviceLost; continue; }
                state.Abandoned = true;
                reasons[i] = state.Converting ? StillCopyingReason : $"no frame in {timeoutMs} ms";
            }
        }
        if (Monitor.TryEnter(_gate, GateBudgetMs))
        {
            try
            {
                try { context.Flush(); } catch { }
                // Trim releases the driver pools grown by the staging copies, which would otherwise stay in the working set.
                try { using IDXGIDevice3 dxgi = device.QueryInterface<IDXGIDevice3>(); dxgi.Trim(); } catch { }
                // WGC can report a driver reset as its own COM failure, so ask the device directly.
                try { if (device.DeviceRemovedReason.Failure) lost = true; } catch { lost = true; }
            }
            finally { Monitor.Exit(_gate); }
        }
        else log.Warn("capture: the flush and trim were skipped, the graphics device was still busy");
        if (lost) { log.Warn("capture: the graphics device was lost; a new one is made for the next snip"); ReleaseDevice(); }
        return reasons;
    }

    /// <summary>
    /// The HDR frame kept on the graphics card, or null to take the staging path: the shaders could not be made on this
    /// device, which is logged once and not tried again until the device is replaced. A lost device is thrown, as on
    /// the staging path. Called with <see cref="_gate"/> held.
    /// </summary>
    private GpuHdrFrame? KeepLocked(ID3D11Device device, ID3D11Texture2D texture, uint width, uint height)
    {
        if (_gpuFailed) return null;
        try
        {
            _tonemapper ??= GpuTonemapper.Create(device, _gate, log);
            return _tonemapper.Keep(texture, width, height);
        }
        catch (SharpGenException e) when (IsDeviceLoss(e)) { throw; }
        catch (Exception e)
        {
            _gpuFailed = true;
            log.Warn("capture: the GPU tonemap is unavailable on this graphics device, HDR frames take the CPU path: " + e.Message);
            return null;
        }
    }

#if TONESNIP_HARNESS
    /// <summary>
    /// An HDR frame made from CPU pixels on the capture's device, for the harnesses: synthetic frames that go through
    /// the same GPU path as captured ones. Null where that path is unavailable.
    /// </summary>
    internal GpuHdrFrame? Upload(int width, int height, HalfRowFill fill)
    {
        GpuTonemapper? gpu;
        if (!Monitor.TryEnter(_gate, GateBudgetMs)) throw new TimeoutException($"the graphics device was still busy after {GateBudgetMs} ms");
        try
        {
            (ID3D11Device device, _, _) = EnsureDeviceLocked();
            if (_gpuFailed) return null;
            try { gpu = _tonemapper ??= GpuTonemapper.Create(device, _gate, log); }
            catch (Exception e)
            {
                _gpuFailed = true;
                log.Warn("capture: the GPU tonemap is unavailable on this graphics device: " + e.Message);
                return null;
            }
        }
        finally { Monitor.Exit(_gate); }
        return gpu.Upload(width, height, fill);
    }
#endif

    private sealed class OutputState
    {
        public bool Converting, Done, Abandoned, DeviceLost;
        public string? Reason = "not started";
    }

    /// <summary>
    /// Takes one frame from the item <paramref name="open"/> returns (with the size to make its frame pool at) and hands
    /// it over. <paramref name="expect"/> is a monitor's size, which the frame must match; null for a window, whose
    /// frame is whatever size the window is when it arrives.
    /// </summary>
    private void One(int index, Func<(Stream, global::Windows.Graphics.SizeInt32)> open, (int Width, int Height)? expect, bool cursor,
                     ID3D11Device device, ID3D11DeviceContext context, IDirect3DDevice winrt,
                     OutputState state, FrameConsumer consume, HdrFrameConsumer? hdr, int timeoutMs)
    {
        string? reason = null;
        bool lost = false;
        long deadline = Environment.TickCount64 + timeoutMs;
        int Remaining() => (int)Math.Max(0, deadline - Environment.TickCount64);
        Direct3D11CaptureFrame? frame = null;
        try
        {
            (Stream stream, global::Windows.Graphics.SizeInt32 size) = open();
            using Direct3D11CaptureFramePool pool = Direct3D11CaptureFramePool.CreateFreeThreaded(winrt, stream.Format, 1, size);
            using var arrived = new ManualResetEventSlim();
            pool.FrameArrived += (_, _) => { try { arrived.Set(); } catch (ObjectDisposedException) { } };   // a frame racing a timed-out teardown
            using GraphicsCaptureSession session = pool.CreateCaptureSession(stream.Item);
            session.IsCursorCaptureEnabled = cursor;
            try { session.IsBorderRequired = false; } catch (Exception e) { log.Debug("capture: the border stays on: " + e.Message); }
            session.StartCapture();
            global::Windows.Graphics.SizeInt32 content;
            for (int attempt = 0; ; attempt++)
            {
                if (!arrived.Wait(Remaining())) { reason = $"no frame in {timeoutMs} ms"; return; }
                arrived.Reset();
                frame = pool.TryGetNextFrame();
                if (frame == null) { reason = "the frame pool was empty"; return; }
                content = frame.ContentSize;
                // A window that grew after its pool was made has its frame cut to the pool: the pool is remade at the
                // new size and the next frame taken instead, once.
                if (expect == null && attempt == 0 && (content.Width > size.Width || content.Height > size.Height))
                {
                    log.Debug($"capture: the window grew from {size.Width}x{size.Height} to {content.Width}x{content.Height}; capturing again");
                    frame.Dispose(); frame = null;
                    size = content;
                    pool.Recreate(winrt, stream.Format, 1, size);
                    continue;
                }
                break;
            }
            // Closed before the pool, which is declared first.
            using Direct3D11CaptureFrame taken = frame;
            frame = null;
            // Check the frame's content size, not the pool's: after a mode change or rotation the enumeration can be stale
            // and a pool created from it would always match.
            if (expect is { } o && (content.Width != o.Width || content.Height != o.Height)) { reason = $"the frame is {content.Width}x{content.Height}, the monitor {o.Width}x{o.Height}"; return; }
            if (content.Width <= 0 || content.Height <= 0) { reason = $"the frame is empty ({content.Width}x{content.Height})"; return; }
            // The surface is its own IClosable WinRT object: closed here rather than left to a finalizer holding a
            // monitor-sized texture.
            using IDirect3DSurface surface = taken.Surface;
            using ID3D11Texture2D texture = TextureOf(surface);
            Texture2DDescription d = texture.Description;
            // A window's frame can be smaller than its surface (it shrank since the pool was made): only the content is
            // the window.
            uint width = Math.Min(d.Width, (uint)content.Width), height = Math.Min(d.Height, (uint)content.Height);
            lock (state) { if (state.Abandoned) return; }
            if (!Monitor.TryEnter(_gate, Math.Max(Remaining(), 250))) { reason = "the graphics device was busy"; return; }
            Action? finish = null;
            GpuHdrFrame? kept = null;
            try
            {
                // Converting is set only with the gate held, so an output abandoned while waiting for it never starts a copy.
                lock (state)
                {
                    if (state.Abandoned) return;
                    state.Converting = true;
                }
                if (hdr != null && d.Format == Format.R16G16B16A16_Float) kept = KeepLocked(device, texture, width, height);
                if (kept == null && consume(index, (int)width, (int)height, d.Format) is { } sink)
                {
                    ReadBands(device, context, texture, d.Format, (int)width, (int)height, sink.Rows);
                    finish = sink.Then;
                }
            }
            finally { Monitor.Exit(_gate); }
            // The frame is the consumer's from here, except when the handover itself throws (disposing twice is harmless).
            if (kept != null)
            {
                try { finish = hdr!(index, kept); }
                catch { kept.Dispose(); throw; }
            }
            // Still Converting, so the caller waits for it as for the copy, but with the device free.
            finish?.Invoke();
        }
        catch (SharpGenException e) when (IsDeviceLoss(e))
        {
            reason = "graphics device lost: " + e.ResultCode.Description;
            lost = true;
        }
        catch (Exception e) { reason = e.GetType().Name + ": " + e.Message; }
        finally
        {
            frame?.Dispose();   // only when leaving from inside the frame loop
            lock (state)
            {
                state.Reason = reason;
                state.DeviceLost = lost;
                state.Done = true;
                Monitor.PulseAll(state);
            }
        }
    }

    /// <summary>
    /// Reads the top-left <paramref name="width"/> x <paramref name="height"/> of <paramref name="source"/> into
    /// <paramref name="rows"/> a band at a time, through two staging bands of at most <paramref name="bandBytes"/>:
    /// while one band is read, the GPU copies the next. Called with the device lock held.
    /// <para>Never a frame-sized staging texture. The driver keeps a freed staging texture's memory for a while after it
    /// is disposed, flushed and trimmed, and lets it go when it chooses, so a monitor-sized one per snip stayed
    /// committed between snips: 38 MB for an HDR 3440x1440 frame, 14 MB for an SDR 1440x2560 one.</para>
    /// </summary>
    internal static void ReadBands(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D source, Format format, int width, int height,
                                   FrameRows rows, int bandBytes = GpuTonemapper.BandBytes)
    {
        int bytesPerPixel = format == Format.R16G16B16A16_Float ? 8 : 4;
        int bandRows = ReadbackBand.Rows(width, height, bytesPerPixel, bandBytes), bands = (height + bandRows - 1) / bandRows;
        var staging = new ID3D11Texture2D?[Math.Min(2, bands)];
        try
        {
            for (int i = 0; i < staging.Length; i++)
                staging[i] = device.CreateTexture2D(new Texture2DDescription(format, (uint)width, (uint)bandRows, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
            CopyBands(context, source, staging, width, height, bandRows, rows);
        }
        finally
        {
            foreach (ID3D11Texture2D? s in staging) s?.Dispose();
        }
    }

    /// <summary>
    /// The readback loop under <see cref="ReadBands"/> and <see cref="GpuTonemapper.ReadBgra"/>: the top-left
    /// <paramref name="width"/> x <paramref name="height"/> of <paramref name="source"/>, <paramref name="bandRows"/>
    /// rows at a time, alternating between the two <paramref name="staging"/> textures (one is enough for a single
    /// band), each at least that size. While one band is read, the GPU copies the next. Called with the device lock held.
    /// </summary>
    internal static void CopyBands(ID3D11DeviceContext context, ID3D11Texture2D source, ID3D11Texture2D?[] staging, int width, int height, int bandRows, FrameRows rows)
    {
        int bands = (height + bandRows - 1) / bandRows;
        void Issue(int band)
        {
            int top = band * bandRows, h = Math.Min(bandRows, height - top);
            context.CopySubresourceRegion(staging[band & 1]!, 0, 0, 0, 0, source, 0, new Vortice.Mathematics.Box(0, top, 0, width, top + h, 1));
        }
        Issue(0);
        if (bands > 1) Issue(1);
        for (int band = 0; band < bands; band++)
        {
            ID3D11Texture2D s = staging[band & 1]!;
            int top = band * bandRows, h = Math.Min(bandRows, height - top);
            MappedSubresource m = context.Map(s, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);   // waits for the copy
            try { rows(top, h, m.DataPointer, (int)m.RowPitch); }
            finally { context.Unmap(s, 0); }
            if (band + 2 < bands) Issue(band + 2);
        }
    }

    /// <summary>A driver reset, removal or hang, as the capture and the GPU tonemap see it.</summary>
    private static bool IsDeviceLoss(SharpGenException e)
        => e.ResultCode == Vortice.DXGI.ResultCode.DeviceRemoved || e.ResultCode == Vortice.DXGI.ResultCode.DeviceReset || e.ResultCode == Vortice.DXGI.ResultCode.DeviceHung;

    /// <summary>
    /// The D3D11 device every capture uses, created on first use and kept until <see cref="ReleaseDevice"/> because
    /// creating it is slow. Multithread-protected, since each frame pool raises FrameArrived on its own thread; the
    /// context is only used under the gate. Called with <see cref="_gate"/> held.
    /// <para>A kept device found lost since the last capture is replaced first: an overlay readout or the snip's
    /// tonemap may have found it lost (<see cref="GpuTonemapper.Lost"/>) after that capture's own check, and every
    /// frame kept on it would be unreadable.</para>
    /// </summary>
    private (ID3D11Device, ID3D11DeviceContext, IDirect3DDevice) EnsureDeviceLocked()
    {
        if (_device != null && (_tonemapper is { Lost: true } || Removed(_device)))
        {
            log.Warn("capture: the graphics device was lost since the last snip; a new one is made");
            ReleaseStreams();
            ReleaseDeviceLocked();
        }
        if (_device == null)
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
            using (ID3D11Multithread mt = device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
            _device = device;
            _context = context;
            _winrtDevice = WinRtDevice(device);
            log.Debug("capture: graphics device created");
        }
        return (_device, _context!, _winrtDevice!);
    }

    private static bool Removed(ID3D11Device device)
    {
        try { return device.DeviceRemovedReason.Failure; } catch { return true; }
    }

    /// <summary>Releases the device between bursts of snips (the grabber calls this when it releases its frame
    /// buffers); the next snip creates a new one. Skipped, with a warning, while the device is busy.</summary>
    public void ReleaseDevice()
    {
        ReleaseStreams();   // released with the device, so a new device starts from new items
        if (!Monitor.TryEnter(_gate, GateBudgetMs)) { log.Warn("capture: the graphics device was not released, it was still busy"); return; }
        try { ReleaseDeviceLocked(); }
        finally { Monitor.Exit(_gate); }
    }

    private void ReleaseDeviceLocked()
    {
        _tonemapper?.Release(); _tonemapper = null;   // frames still alive keep their own reference until disposed
        _gpuFailed = false;
        if (_device == null) return;
        _winrtDevice?.Dispose(); _winrtDevice = null;
        _context?.ClearState(); _context?.Flush(); _context?.Dispose(); _context = null;
        _device.Dispose(); _device = null;
        log.Debug("capture: graphics device released");
    }

    /// <summary>
    /// Asked once per process. An unpackaged app is allowed borderless capture outright; a packaged one declares
    /// graphicsCaptureWithoutBorder and is asked once per install. A refusal only shows the yellow border briefly.
    /// </summary>
    private void AskForBorderlessOnce()
    {
        if (_accessAsked) return;
        _accessAsked = true;
        try
        {
            // A packaged app's first request shows a consent prompt. The snip waits for the answer and for the prompt to
            // close; capturing sooner puts the prompt in the snip.
            bool prompt = BorderlessPromptPending();
            BorderlessConsent.Plan plan = BorderlessConsent.PlanFor(prompt);
            var ask = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask();
            bool answered = ask.Wait(plan.AnswerWaitMs);
            log.Info("capture: borderless access " + (answered ? ask.Result.ToString() : $"not answered in {plan.AnswerWaitMs / 1000} s") + (prompt ? " (the user was asked)" : ""));
            if (plan.SettleMs > 0)
            {
                Thread.Sleep(plan.SettleMs);
                // Bounded like the snip's own wait: with no composition coming, an unbounded flush would hold this grab
                // and every one after it.
                if (!Dwm.FlushTwice().Wait(Dwm.CompositionBudget))
                    log.Warn($"capture: DWM did not compose within {Dwm.CompositionBudget.TotalMilliseconds:F0} ms after the borderless prompt; capturing anyway");
            }
        }
        catch (Exception e) { log.Debug("capture: borderless access not asked: " + e.Message); }
    }

    /// <summary>Whether asking for a borderless capture would show the user a prompt, checked without showing it.</summary>
    private bool BorderlessPromptPending()
    {
        try
        {
            return AppCapability.Create("graphicsCaptureWithoutBorder").CheckAccess() == AppCapabilityAccessStatus.UserPromptRequired;
        }
        catch (Exception e) { log.Debug("capture: borderless access state unknown: " + e.Message); return false; }
    }

    public void Dispose()
    {
        ReleaseDevice();
        lock (_displayGate) _displays = null;
    }

    // ----- WinRT interop -----

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static Guid _itemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    /// <summary>The GraphicsCaptureItem factory's interop interface, fetched once so each snip does not create a COM
    /// wrapper that only a finalizer releases.</summary>
    private static readonly Lazy<IntPtr> ItemFactory = new(ItemFactoryInterop);

    /// <summary>The GraphicsCaptureItem activation factory's IGraphicsCaptureItemInterop, held for the life of the
    /// process.</summary>
    private static unsafe IntPtr ItemFactoryInterop()
    {
        IObjectReference factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, IGraphicsCaptureItemInterop.IID_Guid, out IntPtr interop));
        return interop;
    }

    /// <summary>
    /// A monitor's capture item, kept across snips and released with the device or on a display change, because an item
    /// created per snip leaks ALPC ports and completion packets. The frame pool and session cannot be kept (a second
    /// session on a pool fails with E_UNEXPECTED, even after Recreate), so both are created and closed per snip.
    /// </summary>
    private sealed class Stream : IDisposable
    {
        public required DirectXPixelFormat Format;
        public required global::Windows.Graphics.SizeInt32 Size;
        public required GraphicsCaptureItem Item;
        public required IObjectReference ItemReference;
        /// <summary>A window item's Closed handler (<see cref="WindowStreamFor"/>), removed when the item is let go so
        /// the item does not keep this capture object alive.</summary>
        public global::Windows.Foundation.TypedEventHandler<GraphicsCaptureItem, object>? OnClosed;

        /// <summary>A new stream for <paramref name="item"/>, holding its own reference to the item's native object.</summary>
        public static Stream For(GraphicsCaptureItem item, DirectXPixelFormat format)
            => new() { Format = format, Size = item.Size, Item = item, ItemReference = ((IWinRTObject)item).NativeObject };

        public void Dispose()
        {
            if (OnClosed != null) { try { Item.Closed -= OnClosed; } catch { } OnClosed = null; }
            ItemReference.Dispose();   // GraphicsCaptureItem is not IClosable: released here, not by a finalizer
        }
    }

    /// <summary>The kept streams by HMONITOR. Touched only under <see cref="_streamGate"/>.</summary>
    private readonly Dictionary<IntPtr, Stream> _streams = new();

    private Stream StreamFor(OutputHandle o)
    {
        var format = o.Hdr ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        lock (_streamGate)
        {
            if (_streams.TryGetValue(o.Monitor, out Stream? kept))
            {
                if (kept.Format == format && kept.Size.Width == o.Width && kept.Size.Height == o.Height) return kept;
                kept.Dispose();   // the monitor went in or out of HDR, or changed mode
                _streams.Remove(o.Monitor);
            }
        }
        // Created outside the lock: a capture-system call that never returns must not block other monitors' lookups.
        Stream stream = Stream.For(CreateItem(o.Monitor), format);
        lock (_streamGate)
        {
            if (_streams.TryGetValue(o.Monitor, out Stream? raced)) { stream.Dispose(); return raced; }
            _streams[o.Monitor] = stream;
        }
        return stream;
    }

    /// <summary>The last window captured on its own and its item, kept for the same reason as a monitor's
    /// (<see cref="Stream"/>): repeated active-window snips are usually of the same window. Only one, since any window
    /// may be next. The window's process is kept with it: a closed window's handle can be reused by a window of another
    /// process, which the kept item would not capture. Under <see cref="_streamGate"/>.</summary>
    private (IntPtr Window, uint Process, Stream Stream)? _windowStream;

    /// <summary>The kept item of <paramref name="window"/>, or a new one that replaces the kept one. A window's item
    /// reports the window's current size, so unlike a monitor's it is not remade when the size changes.</summary>
    private Stream WindowStreamFor(IntPtr window, bool hdr)
    {
        var format = hdr ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        User32.GetWindowThreadProcessId(window, out uint process);
        lock (_streamGate)
        {
            if (_windowStream is { } kept && kept.Window == window && kept.Process == process && process != 0)
            {
                if (kept.Stream.Format == format) return kept.Stream;
                // Same item, other format: the pool, not the item, carries it.
                var reformatted = new Stream { Format = format, Size = kept.Stream.Size, Item = kept.Stream.Item, ItemReference = kept.Stream.ItemReference, OnClosed = kept.Stream.OnClosed };
                _windowStream = (window, process, reformatted);
                return reformatted;
            }
        }
        Stream stream = Stream.For(CreateItem(window, forWindow: true), format);
        // The window closing ends the item for good, and its handle may soon name another window: the kept item is let
        // go then, rather than at the next active-window snip's failed capture.
        stream.OnClosed = (closed, _) => ForgetWindowItem(closed);
        stream.Item.Closed += stream.OnClosed;
        lock (_streamGate)
        {
            _windowStream?.Stream.Dispose();
            _windowStream = (window, process, stream);
        }
        return stream;
    }

    /// <summary>Forgets the kept window item, after a capture of it failed: the window may have closed, and a new
    /// window can reuse its handle.</summary>
    public void ForgetWindow(IntPtr window) => ForgetWindowWhere(kept => kept.Window == window);

    /// <summary>The kept window item's window closed (GraphicsCaptureItem.Closed, on a capture-system thread).</summary>
    private void ForgetWindowItem(GraphicsCaptureItem closed)
    {
        if (ForgetWindowWhere(kept => ReferenceEquals(kept.Stream.Item, closed)))
            log.Debug("window capture: the kept window's item was released, the window closed");
    }

    /// <summary>Lets the kept window item go when <paramref name="match"/> says it is the one; returns whether it was.</summary>
    private bool ForgetWindowWhere(Func<(IntPtr Window, uint Process, Stream Stream), bool> match)
    {
        lock (_streamGate)
        {
            if (_windowStream is not { } kept || !match(kept)) return false;
            try { kept.Stream.Dispose(); } catch { }
            _windowStream = null;
            return true;
        }
    }

    private void ReleaseStreams()
    {
        lock (_streamGate)
        {
            foreach (Stream s in _streams.Values) { try { s.Dispose(); } catch { } }
            _streams.Clear();
            try { _windowStream?.Stream.Dispose(); } catch { }
            _windowStream = null;
        }
    }

    private static unsafe GraphicsCaptureItem CreateItem(IntPtr handle, bool forWindow = false)
    {
        var interop = (IGraphicsCaptureItemInterop*)ItemFactory.Value;
        Guid iid = _itemIid;
        void* p;
        if (forWindow) interop->CreateForWindow((HWND)handle, &iid, &p);
        else interop->CreateForMonitor((HMONITOR)handle, &iid, &p);
        try { return GraphicsCaptureItem.FromAbi((IntPtr)p); }
        finally { Marshal.Release((IntPtr)p); }
    }

    private static IDirect3DDevice WinRtDevice(ID3D11Device device)
    {
        using IDXGIDevice dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out IntPtr p));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(p); }
        finally { Marshal.Release(p); }
    }

    private static unsafe ID3D11Texture2D TextureOf(IDirect3DSurface surface)
    {
        IntPtr abi = ((IWinRTObject)surface).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(abi, DxgiInterfaceAccess.IID_Guid, out IntPtr p));
        var access = (DxgiInterfaceAccess*)p;
        try
        {
            Guid iid = typeof(ID3D11Texture2D).GUID;
            void* texture;
            access->GetInterface(&iid, &texture);
            return new ID3D11Texture2D((IntPtr)texture);
        }
        finally { ComPtr.Release(ref access); }
    }
}
