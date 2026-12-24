using System.IO;
using System.Runtime.InteropServices;
using Serilog;

namespace ChurchDisplayApp.Services;

/// <summary>
/// Keeps the Direct3D libraries loaded for the life of the app.
/// VLC loads and releases them for every video. On the church PC, D3D11.dll was unloaded while VLC was still
/// closing a video, which ended the process with an access violation that no exception handler can catch
/// (crash dumps from 2026-11-16, 2026-12-09 and 2026-12-20).
/// </summary>
public static class GraphicsLibraryGuard
{
    // GET_MODULE_HANDLE_EX_FLAG_PIN: the module stays loaded until exit, however often it is freed.
    private const uint PinFlag = 0x00000001;

    private static readonly string[] Libraries = { "dxgi.dll", "d3d11.dll" };

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, string moduleName, out IntPtr module);

    /// <summary>Loads and pins the libraries. Call before VLC starts. A failure is logged and never stops the app.</summary>
    public static void PinLibraries()
    {
        foreach (var name in Libraries)
        {
            try
            {
                var path = Path.Combine(Environment.SystemDirectory, name);
                NativeLibrary.Load(path);
                if (GetModuleHandleEx(PinFlag, path, out _))
                    Log.Information("Graphics library {Library} will stay loaded until the app closes", name);
                else
                    Log.Warning("Could not pin graphics library {Library} (error {Error})", name, Marshal.GetLastWin32Error());
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not load graphics library {Library}", name);
            }
        }
    }
}
