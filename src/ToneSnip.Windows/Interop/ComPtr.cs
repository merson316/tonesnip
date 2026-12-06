using Windows.Win32.System.Com;

namespace ToneSnip.Windows.Interop;

/// <summary>Lifetime help for CsWin32's COM structs, which are raw interface pointers released by hand.</summary>
internal static unsafe class ComPtr
{
    /// <summary>Releases <paramref name="p"/> if it is set, and clears it, so a second call does nothing.</summary>
    public static void Release<T>(ref T* p) where T : unmanaged
    {
        if (p == null) return;
        ((IUnknown*)p)->Release();
        p = null;
    }
}
