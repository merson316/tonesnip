using System.Runtime.InteropServices;
using ToneSnip.Core.Capture;
using ToneSnip.Core.Geometry;
using ToneSnip.Core.Imaging;
using ToneSnip.Windows.Interop;
using ToneSnip.Windows.Overlay;
using Xunit;
using Gp = ToneSnip.Windows.Imaging.GdiPlus;

namespace ToneSnip.Windows.Tests;

/// <summary>
/// The overlay paints through a band of rows at a time (<see cref="OverlayWindow.BandRows"/>). Whatever the band
/// height, what reaches the window must be byte for byte what one whole-monitor buffer gave: each state is painted into
/// a memory DC by a window with one band, the production band and short ones (an odd 37 rows stresses every edge), and
/// the results compared. The windows are created but never shown.
/// </summary>
public class OverlayBandTests
{
    // An odd-sized monitor away from the origin, so screen and monitor-local coordinates differ on both axes.
    private static readonly IntRect Monitor = new(-300, 120, 613, 517);
    private const int W = 613, H = 517;

    /// <summary>Monitor-local to screen.</summary>
    private static IntRect S(int l, int t, int w, int h) => new(Monitor.Left + l, Monitor.Top + t, w, h);
    private static (int, int) P(int x, int y) => (Monitor.Left + x, Monitor.Top + y);

    /// <summary>The whole monitor; several disjoint rectangles straddling band edges (painted through the update
    /// region); one rectangle straddling a band edge.</summary>
    private static readonly IntRect[][] Updates =
    [
        [new(0, 0, W, H)],
        [new(10, 250, 100, 20), new(200, 30, 50, 400), new(400, 500, 213, 17), new(0, 0, 7, 3), new(300, 180, 120, 160)],
        [new(33, 220, 380, 90)],
    ];

    public static TheoryData<string> States => new(StateNames);
    private static readonly string[] StateNames =
    [
        "dim", "hover-normal", "normal-full-monitor", "normal-past-edges", "viewfinder", "viewfinder-corner",
        "guides", "guides-crosshair", "picking", "lasso", "annotating", "annotating-nothing-selected",
    ];

    private static void Arrange(string state, FakeHost h)
    {
        switch (state)
        {
            case "dim": break;
            case "hover-normal": h.Hover = S(50, 200, 250, 130); h.CursorAt = P(120, 255); break;
            case "normal-full-monitor": h.Selected = S(0, 0, W, H); h.CursorAt = P(W - 1, H - 1); break;
            case "normal-past-edges": h.Selected = S(-40, 250, W + 80, H); h.CursorAt = P(5, 300); break;
            case "viewfinder":
                h.Style = FrameStyle.Viewfinder; h.Selected = S(60, 240, 300, 40); h.Label = "300 x 40"; h.CursorAt = P(300, 254); break;
            case "viewfinder-corner":
                h.Style = FrameStyle.Viewfinder; h.Selected = S(0, 0, W, 257); h.Label = "613 x 257"; h.CursorAt = P(W - 2, 2); break;
            case "guides":
                h.Style = FrameStyle.Guides; h.Selected = S(100, 150, 250, 220); h.Label = "250 x 220"; h.CursorAt = P(340, 250); break;
            case "guides-crosshair": h.Style = FrameStyle.Guides; h.CursorAt = P(200, 256); break;
            case "picking": h.Picking = true; h.Selected = S(20, 20, 500, 400); h.CursorAt = P(400, 240); break;
            case "lasso":
                h.Lasso = [P(10, 10), P(300, 240), P(310, 270), P(50, 500), P(600, 512), P(612, 2), P(10, 10)];
                h.CursorAt = P(600, 512);
                break;
            case "annotating": h.Annotating = h.HasDocument = true; h.Selected = S(30, 100, 500, 380); h.CursorAt = P(250, 260); break;
            case "annotating-nothing-selected": h.Annotating = h.HasDocument = true; h.CursorAt = P(250, 260); break;
            default: throw new ArgumentException(state);
        }
    }

    [Theory]
    [MemberData(nameof(States))]
    public void A_band_at_a_time_paints_what_one_whole_monitor_buffer_does(string state)
    {
        // The hatch brush lines up on multiples of 8 only, which production band tops always are; 37 rows run without it.
        Compare(state, hatch: true, int.MaxValue, OverlayWindow.BandRows, 40, 8);
        Compare(state, hatch: false, int.MaxValue, OverlayWindow.BandRows, 37, 1);
    }

    private static void Compare(string state, bool hatch, params int[] bands)
    {
        BgraImage frame = Frame();
        foreach (IntRect[] update in Updates)
        {
            byte[]? reference = null;
            foreach (int rows in bands)
            {
                var host = new FakeHost { Hatch = hatch };
                Arrange(state, host);
                byte[] got = Paint(frame, host, rows, update);
                if (reference == null)
                {
                    reference = got;
                    AssertOnlyInside(got, update, state);
                    continue;
                }
                int at = got.AsSpan().CommonPrefixLength(reference);
                Assert.True(at == got.Length,
                    $"{state}, hatch {hatch}, update [{string.Join(", ", update)}]: band {rows} differs at x {at / 4 % W}, y {at / 4 / W}");
            }
        }
    }

    /// <summary>The reference painted inside the update and nowhere else (the sentinel survives outside it).</summary>
    private static void AssertOnlyInside(byte[] bgra, IntRect[] update, string state)
    {
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                bool inside = false;
                foreach (IntRect r in update) inside |= r.Contains(x, y);
                bool sentinel = BitConverter.ToUInt32(bgra, (y * W + x) * 4) == Sentinel;
                if (inside == sentinel) Assert.Fail($"{state}: pixel {x},{y} {(inside ? "not painted" : "painted outside the update")}");
            }
    }

    private const uint Sentinel = 0x5A3C1E0F;   // not a pixel any state paints: its alpha is not 255

    /// <summary>A frame with detail everywhere: gradients and a fine checker, so a misplaced row shows.</summary>
    private static BgraImage Frame()
    {
        var img = BgraImage.Blank(W, H);
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                img.Data[i] = (byte)(x * 255 / W);
                img.Data[i + 1] = (byte)(y * 255 / H);
                img.Data[i + 2] = (((x >> 2) ^ (y >> 2)) & 1) == 0 ? (byte)230 : (byte)40;
                img.Data[i + 3] = 255;
            }
        return img;
    }

    /// <summary>One paint of <paramref name="update"/> by a window with <paramref name="rows"/>-row bands, read back
    /// from a monitor-sized memory DC filled with <see cref="Sentinel"/> first.</summary>
    private static unsafe byte[] Paint(BgraImage frame, FakeHost host, int rows, IntRect[] update)
    {
        using var window = new OverlayWindow(Monitor, frame, host, null, null, rows);
        if (host.HasDocument) window.RenderDirty(IntRect.Empty);
        IntPtr screen = User32.GetDC(IntPtr.Zero);
        IntPtr dc = Gdi32.CreateCompatibleDC(screen);
        IntPtr dib = Gdi32.CreateTopDownDib(screen, W, H, out IntPtr bits);
        _ = User32.ReleaseDC(IntPtr.Zero, screen);
        Assert.NotEqual(IntPtr.Zero, dib);
        IntPtr old = Gdi32.SelectObject(dc, dib);
        try
        {
            new Span<uint>((void*)bits, W * H).Fill(Sentinel);
            Assert.True(window.PaintTo(dc, update));
            Gdi32.GdiFlush();
            var copy = new byte[W * H * 4];
            Marshal.Copy(bits, copy, 0, copy.Length);
            return copy;
        }
        finally
        {
            Gdi32.SelectObject(dc, old);
            Gdi32.DeleteObject(dib);
            Gdi32.DeleteDC(dc);
        }
    }

    private sealed class FakeHost : IOverlayHost
    {
        public IntRect Selected, Hover;
        public (int, int) CursorAt = (-100000, -100000);
        public List<(int X, int Y)> Lasso = [];
        public FrameStyle Style = FrameStyle.Normal;
        public string? Label;
        public bool Hatch;

        public IntRect Selection => Selected;
        IntRect IOverlayHost.Hover => Hover;
        public IntRect Shown => Selected.IsEmpty ? Hover : Selected;
        public IReadOnlyList<(int X, int Y)> Path => Lasso;
        public (int X, int Y) Cursor => CursorAt;
        public bool Annotating { get; set; }
        public bool DrawingActive => false;
        public bool HasDocument { get; set; }
        public IntRect? DocumentCovers => null;
        public bool Picking { get; set; }
        public string? PillText(IntRect monitor) => "1234 x 567   203 nits";
        public string? SelectionLabel => Label;
        public FrameStyle FrameStyle => Style;
        public uint FrameAccent => 0xFF0078D4;
        public string WindowTitle => "band test";

        public void OnMouseMove(int x, int y) { }
        public void OnMouseDown(int x, int y) { }
        public void OnMouseUp(int x, int y) { }
        public void OnRightClick() { }
        public void OnWheel(int delta) { }
        public void OnCaptureLost() { }
        public void OnKey(int vk, bool ctrl, bool shift, bool alt, bool repeat) { }
        public void OnActivated(IntPtr hwnd) { }
        public void OnFirstPaint() { }
        public void Fail(Exception error) => throw error;

        /// <summary>The frame with its colours swapped in a box across two bands, so the back buffer differs from it.</summary>
        public IntRect RenderShapes(BgraImage baseImg, IntRect monitor, BgraImage target, IntRect? dirty)
        {
            Array.Copy(baseImg.Data, target.Data, baseImg.Data.Length);
            for (int y = 200; y < 320; y++)
                for (int x = 80; x < 400; x++)
                {
                    int i = (y * W + x) * 4;
                    (target.Data[i], target.Data[i + 2]) = (target.Data[i + 2], target.Data[i]);
                }
            return new IntRect(0, 0, W, H);
        }

        /// <summary>GDI+ drawing like the real chrome's: antialiased strokes, a dashed outline, text, filled ellipses
        /// and a hatch, all across band edges, placed through <paramref name="monitor"/> as the real chrome is.</summary>
        public void DrawChrome(IntPtr hdc, IntRect monitor)
        {
            float X(int sx) => sx - monitor.Left;
            float Y(int sy) => sy - monitor.Top;
            using Gp.Graphics g = Gp.Graphics.FromHdc(hdc);
            g.Smoothing = Gp.SmoothingMode.AntiAlias;
            g.TextRendering = Gp.TextRenderingHint.AntiAliasGridFit;
            g.PixelOffset = Gp.PixelOffsetMode.Half;
            using Gp.Pen thick = new(0xE0FF4A4A, 4f), dark = new(0xA0000000, 3f), dash = new(0xDCFFFFFF, 1f);
            dash.DashStyle = Gp.DashStyle.Dash;
            g.DrawEllipse(thick, X(Monitor.Left + 90), Y(Monitor.Top + 170), 310, 190);
            g.DrawLine(thick, X(Monitor.Left + 3), Y(Monitor.Top + 5), X(Monitor.Left + 610), Y(Monitor.Top + 511));
            g.DrawRectangle(dark, X(Monitor.Left + 40), Y(Monitor.Top + 230), 260, 60);
            g.DrawRectangle(dash, X(Monitor.Left + 40), Y(Monitor.Top + 230), 260, 60);
            using Gp.Brush white = Gp.Brush.Solid(0xFFFFFFFF);
            for (int i = 0; i < 6; i++) g.FillEllipse(white, X(Monitor.Left + 50 + i * 60) - 4.5f, Y(Monitor.Top + 252 + i) - 4.5f, 9, 9);
            using Gp.FontFamily family = Gp.FontFamily.TryCreate("Segoe UI") ?? Gp.FontFamily.GenericSansSerif();
            using Gp.Font font = new(family, 28f, Gp.FontStyle.Regular);
            using Gp.StringFormat format = Gp.StringFormat.GenericTypographic();
            g.DrawString("Band edge Ag", font, white, new Gp.RectF(X(Monitor.Left + 320), Y(Monitor.Top + 240), 280, 50), format);
            if (Hatch)
            {
                using Gp.Brush hatch = Gp.Brush.Hatch(Gp.HatchStyle.DiagonalCross, 0x78FFFFFF, 0x3C000000);
                g.FillRectangle(hatch, X(Monitor.Left + 420), Y(Monitor.Top + 100), 150, 400);
            }
        }

        public void Zebra(BgraImage back, IntRect monitor, IntRect painted) { }
    }
}
