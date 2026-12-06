using System.Globalization;
using System.Runtime.InteropServices;

namespace ToneSnip.App;

/// <summary>
/// Loads the self-contained Windows App SDK, in place of the SDK's own module initializer (switched off with
/// WindowsAppSdkUndockedRegFreeWinRTInitialize in ToneSnip.csproj), which ran before <c>Main</c> and so before a
/// Native AOT single exe could unpack the files it loads (<see cref="SingleExePayload"/>).
/// <para>Does what that initializer did, against the folder the files are really in: names it in
/// MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY, which the SDK's registration-free WinRT activation and MRT resolve
/// files against, stamps the owning process id beside it (the SDK ignores the folder in a child process), and loads
/// Microsoft.WindowsAppRuntime.dll, which installs that activation. For an unpacked payload the folder is also added
/// to the DLL search path, for the SDK's DLLs that load one another by name.</para>
/// </summary>
internal static partial class WindowsAppSdkLoader
{
    /// <summary>The folder the Windows App SDK's files are in, ending in a separator; set by <see cref="Load"/>.</summary>
    public static string RuntimeDirectory { get; private set; } = AppContext.BaseDirectory;

    /// <summary>Call first in <c>Main</c>, before anything touches WinRT.</summary>
    public static unsafe void Load()
    {
        string? unpacked = SingleExePayload.Unpack();
        if (unpacked != null)
        {
            RuntimeDirectory = unpacked;
            if (!SetDllDirectoryW(unpacked)) Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        }
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", RuntimeDirectory);
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY_PID", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        // Loaded by full path: a DllImport by name does not search the unpacked folder. The export does nothing; loading
        // the DLL is what installs the activation, and calling it keeps that step explicit, as the SDK's initializer has it.
        IntPtr runtime = NativeLibrary.Load(Path.Combine(RuntimeDirectory, "Microsoft.WindowsAppRuntime.dll"));
        _ = ((delegate* unmanaged[Stdcall]<int>)NativeLibrary.GetExport(runtime, "WindowsAppRuntime_EnsureIsLoaded"))();
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDllDirectoryW(string path);
}
