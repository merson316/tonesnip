using System.Runtime.InteropServices;
using ToneSnip.Core.Diagnostics;
using ToneSnip.Windows.Overlay;

namespace ToneSnip.Windows.Interop;

/// <summary>
/// A window class registered once per process for the windows of one kind (<typeparamref name="T"/>), with a single
/// window procedure that finds the instance by HWND: a per-instance procedure would leave a second window routing its
/// messages to the first instance's (possibly dead) delegate. Registered with the first window and unregistered with
/// the last, so nothing is left registered between snips.
/// <para>Keep the instance in a static field: the class holds a raw function pointer to its procedure delegate, which
/// this object keeps rooted.</para>
/// </summary>
internal sealed class WindowClass<T>(string name, uint style, WindowClass<T>.Dispatcher dispatch) where T : class
{
    /// <summary>The instance's window procedure.</summary>
    public delegate IntPtr Dispatcher(T self, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly Dictionary<IntPtr, T> _live = new();
    private readonly object _gate = new();
    private bool _registered;
    private Win32.WndProcDelegate? _proc;

    public string Name => name;

    /// <summary>Creates a window of this class for <paramref name="owner"/>, registering the class first if no window
    /// of it exists. Throws when either call fails.</summary>
    public IntPtr Create(T owner, int exStyle, string? title, int windowStyle, int x, int y, int width, int height, ILog? log = null)
    {
        IntPtr instance = Kernel32.GetModuleHandleW(null);
        lock (_gate)
        {
            if (!_registered) Register(instance);
            IntPtr hwnd = User32.CreateWindowExW(exStyle, name, title, windowStyle, x, y, width, height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (_live.Count == 0) Unregister(instance, log);
                throw new InvalidOperationException("CreateWindowExW failed: " + error);
            }
            _live[hwnd] = owner;
            return hwnd;
        }
    }

    /// <summary>The window is going (WM_DESTROY): its messages no longer reach the instance.</summary>
    public void Forget(IntPtr hwnd)
    {
        lock (_gate) _live.Remove(hwnd);
    }

    /// <summary>The window was destroyed: forgotten, and the class unregistered when it was the last one.</summary>
    public void Release(IntPtr hwnd, ILog? log = null)
    {
        lock (_gate)
        {
            _live.Remove(hwnd);
            if (_live.Count == 0 && _registered) Unregister(Kernel32.GetModuleHandleW(null), log);
        }
    }

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        T? self;
        lock (_gate) _live.TryGetValue(hwnd, out self);
        // Messages that arrive before CreateWindowExW returns (WM_NCCREATE, WM_CREATE) have no instance yet.
        return self != null ? dispatch(self, hwnd, msg, wParam, lParam) : User32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void Register(IntPtr instance)
    {
        _proc ??= Proc;
        IntPtr className = Marshal.StringToHGlobalUni(name);
        try
        {
            var wc = new User32.WndClassEx
            {
                Size = (uint)Marshal.SizeOf<User32.WndClassEx>(),
                Style = style,
                WndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                Instance = instance,
                Cursor = IntPtr.Zero,   // no class cursor, so WM_SETCURSOR is the window's to answer
                ClassName = className,
            };
            if (User32.RegisterClassExW(ref wc) == 0) throw new InvalidOperationException("RegisterClassExW failed: " + Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(className); }
        _registered = true;
    }

    /// <summary>
    /// Drops the registration. UnregisterClassW fails while any window of the class exists, so the flag follows the
    /// call's result; otherwise the next window would fail to register an existing class.
    /// </summary>
    private void Unregister(IntPtr instance, ILog? log)
    {
        _registered = !User32.UnregisterClassW(name, instance);
        if (_registered) log?.Warn($"UnregisterClassW({name}) failed: {Marshal.GetLastWin32Error()}");
    }
}
