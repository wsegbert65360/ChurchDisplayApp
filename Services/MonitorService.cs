using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Serilog;

namespace ChurchDisplayApp.Services;

/// <summary>Result of moving the live output onto a monitor.</summary>
public sealed record PlacementResult(bool Success, string Message)
{
    public static PlacementResult Ok(string message = "Placed") => new(true, message);
    public static PlacementResult Fail(string message) => new(false, message);
}

public class MonitorService
{
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumDelegate lpfnEnum, IntPtr dwData);

    // CharSet must match MonitorInfoEx: a Unicode-sized struct passed to the ANSI entry point is rejected,
    // which made every monitor look invalid and enumeration return nothing.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point32 pt, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private const uint MONITOR_DEFAULTTONULL = 0;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private delegate bool MonitorEnumDelegate(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int x;
        public int y;
    }

    public class MonitorBounds
    {
        public int Left { get; set; }
        public int Top { get; set; }
        public int Right { get; set; }
        public int Bottom { get; set; }
        public bool IsPrimary { get; set; }
        public IntPtr Handle { get; set; }

        /// <summary>Windows device name, e.g. <c>\\.\DISPLAY2</c>. Can change when displays are rearranged.</summary>
        public string? DeviceName { get; set; }

        /// <summary>The monitor's own name (e.g. "EPSON PJ"), when Windows reports one.</summary>
        public string? FriendlyName { get; set; }

        /// <summary>Persistent identifier (the monitor's device path), when Windows reports one.</summary>
        public string? MonitorId { get; set; }

        public int Width => Right - Left;
        public int Height => Bottom - Top;

        public override string ToString()
        {
            var name = string.IsNullOrEmpty(FriendlyName) ? DeviceName : $"{FriendlyName} {DeviceName}";
            return $"{name} {Width}x{Height} at ({Left},{Top}){(IsPrimary ? " [Primary]" : "")}".Trim();
        }
    }

    public List<MonitorBounds> GetMonitors()
    {
        var results = new List<MonitorBounds>();

        // Primary method: Win32 EnumDisplayMonitors
        bool EnumCallback(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData)
        {
            MonitorInfoEx mi = new() { cbSize = (uint)Marshal.SizeOf(typeof(MonitorInfoEx)) };
            if (!GetMonitorInfo(hMonitor, ref mi))
                return true; // Skip invalid monitor handles (e.g. disconnected during enumeration)

            const uint MONITORINFOF_PRIMARY = 1;
            bool isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;

            results.Add(new MonitorBounds
            {
                Left = mi.rcMonitor.left,
                Top = mi.rcMonitor.top,
                Right = mi.rcMonitor.right,
                Bottom = mi.rcMonitor.bottom,
                IsPrimary = isPrimary,
                Handle = hMonitor,
                DeviceName = string.IsNullOrEmpty(mi.szDevice) ? null : mi.szDevice
            });

            return true;
        }

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, EnumCallback, IntPtr.Zero);

        // Fallback: If Win32 found fewer than 2, try System.Windows.Forms.Screen.AllScreens
        // which uses a different enumeration method and can detect displays in "Duplicate" mode
        if (results.Count < 2)
        {
            try
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                Log.Information("Screen.AllScreens found {Count} screen(s): {Screens}",
                    screens.Length,
                    string.Join(", ", screens.Select(s => $"{s.DeviceName} {s.Bounds} Primary={s.Primary}")));

                if (screens.Length > results.Count)
                {
                    results.Clear();
                    foreach (var screen in screens)
                    {
                        var center = new Point32
                        {
                            x = screen.Bounds.Left + screen.Bounds.Width / 2,
                            y = screen.Bounds.Top + screen.Bounds.Height / 2
                        };
                        results.Add(new MonitorBounds
                        {
                            Left = screen.Bounds.Left,
                            Top = screen.Bounds.Top,
                            Right = screen.Bounds.Right,
                            Bottom = screen.Bounds.Bottom,
                            IsPrimary = screen.Primary,
                            // A handle lets placement be verified with MonitorFromWindow.
                            Handle = MonitorFromPoint(center, MONITOR_DEFAULTTONULL),
                            DeviceName = screen.DeviceName
                        });
                    }
                    Log.Information("Using Screen.AllScreens fallback: {Count} monitor(s)", results.Count);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Screen.AllScreens fallback failed");
            }
        }

        AddDisplayIdentities(results);

        Log.Information("Found {Count} monitor(s): {Monitors}",
            results.Count,
            string.Join(", ", results.Select(m => m.ToString())));

        return results;
    }

    /// <summary>Fills in friendly names and persistent identifiers from the Windows display configuration.</summary>
    private static void AddDisplayIdentities(List<MonitorBounds> monitors)
    {
        try
        {
            var identities = DisplayConfig.GetIdentitiesByDeviceName();
            foreach (var m in monitors)
            {
                if (m.DeviceName != null && identities.TryGetValue(m.DeviceName, out var id))
                {
                    m.FriendlyName = id.FriendlyName;
                    m.MonitorId = id.DevicePath;
                }
            }
        }
        catch (Exception ex)
        {
            // Identity is an improvement, not a requirement: selection falls back to the device name.
            Log.Warning(ex, "Could not read display identities; using device names only");
        }
    }

    /// <summary>The monitor that holds most of <paramref name="window"/> (the operator's screen for the main window).</summary>
    public MonitorBounds? GetMonitorForWindow(Window window, IReadOnlyList<MonitorBounds> monitors)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return monitors.FirstOrDefault(m => m.IsPrimary);

            var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            return monitors.FirstOrDefault(m => m.Handle == hMon) ?? monitors.FirstOrDefault(m => m.IsPrimary);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not find the monitor for window {Title}", window.Title);
            return monitors.FirstOrDefault(m => m.IsPrimary);
        }
    }

    /// <summary>The window's current rectangle in screen pixels, or null when it has no handle.</summary>
    public static PixelRect? GetWindowPixelRect(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r))
            return null;
        return new PixelRect(r.left, r.top, r.right, r.bottom);
    }

    /// <summary>
    /// Moves a window that is not yet visible onto <paramref name="monitor"/> and checks, still hidden, that its
    /// physical bounds are on that monitor and clear of the operator's screen. The caller shows the window only
    /// when this succeeds, so a failed move can never flash the output over the controls. Does not maximize.
    /// </summary>
    public PlacementResult PreMoveHiddenWindow(Window window, MonitorBounds monitor, MonitorBounds? operatorMonitor = null)
    {
        try
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            // A window hidden while maximized would otherwise keep its old maximized rectangle; the caller
            // maximizes again on the projector after showing it.
            window.WindowState = WindowState.Normal;
            // Twice, as in PositionWindowOnMonitor: the first move can trigger a DPI resize on mixed scaling.
            for (var pass = 0; pass < 2; pass++)
            {
                if (!SetWindowPos(hwnd, IntPtr.Zero, monitor.Left, monitor.Top, monitor.Width, monitor.Height,
                        SWP_NOZORDER | SWP_NOACTIVATE))
                {
                    Log.Warning("SetWindowPos failed (error {Error}) pre-positioning the hidden live window on {Monitor}",
                        Marshal.GetLastWin32Error(), monitor);
                }
            }

            var check = VerifyPlacement(window, monitor, operatorMonitor);
            if (!check.Success)
                Log.Warning("Hidden live window failed its pre-show check: {Message}", check.Message);
            return check;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not pre-position the hidden live window");
            return PlacementResult.Fail($"Could not pre-position the output: {ex.Message}");
        }
    }

    /// <summary>
    /// Places a normal (not maximized) window in the bottom-right corner of <paramref name="monitor"/>,
    /// working in physical pixels. Sizes and margins are in DIPs at the monitor's own scale.
    /// Moves twice: the first move can change the window's DPI, the second uses the monitor's real scale.
    /// </summary>
    public void PlaceInMonitorCorner(Window window, MonitorBounds monitor,
        double widthDip, double heightDip, double rightMarginDip, double bottomMarginDip)
    {
        try
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            for (var pass = 0; pass < 2; pass++)
            {
                uint dpi = 0;
                try { dpi = GetDpiForWindow(hwnd); } catch (EntryPointNotFoundException) { }
                var scale = dpi > 0 ? dpi / 96.0 : 1.0;

                var w = (int)Math.Round(widthDip * scale);
                var h = (int)Math.Round(heightDip * scale);
                var x = monitor.Right - w - (int)Math.Round(rightMarginDip * scale);
                var y = monitor.Bottom - h - (int)Math.Round(bottomMarginDip * scale);
                if (x < monitor.Left) x = monitor.Left;
                if (y < monitor.Top) y = monitor.Top;

                SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not place the test window on {Monitor}", monitor);
        }
    }

    /// <summary>
    /// Moves <paramref name="window"/> onto <paramref name="monitor"/> and maximizes it there.
    /// Refuses (and does not move) when the monitor is no longer connected or is the operator's screen.
    /// The caller must still call <see cref="VerifyPlacement"/> after WPF layout settles, and must not set
    /// Topmost unless both checks succeed.
    /// </summary>
    public PlacementResult PositionWindowOnMonitor(Window window, MonitorBounds monitor,
        MonitorBounds? operatorMonitor = null, IReadOnlyList<MonitorBounds>? currentMonitors = null)
    {
        if (window == null || monitor == null)
            return PlacementResult.Fail("No window or monitor");

        if (currentMonitors != null && !currentMonitors.Any(m => DisplaySelection.SameMonitor(m, monitor)))
            return PlacementResult.Fail($"Monitor {monitor} is no longer connected");

        if (operatorMonitor != null && DisplaySelection.SameMonitor(operatorMonitor, monitor))
            return PlacementResult.Fail($"Monitor {monitor} is the operator's screen");

        try
        {
            // Move the window with Win32 in screen pixels - the same units the monitor bounds are in.
            // Going through WPF's Left/Top means converting pixels to DIPs, and a wrong scale there
            // leaves the window on the operator's screen, where maximizing then keeps it.
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            window.WindowState = WindowState.Normal;

            // Move twice. When the target monitor has a different scale than the one the window is on
            // (4K at 150% vs 1080p at 100%), the first move makes WPF resize the window for the new DPI,
            // which can leave most of it back on the operator's screen. The second move, now that the
            // window already has the target's DPI, puts it at the exact pixel bounds.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (!SetWindowPos(hwnd, IntPtr.Zero, monitor.Left, monitor.Top, monitor.Width, monitor.Height,
                        SWP_NOZORDER | SWP_NOACTIVATE))
                {
                    Log.Warning("SetWindowPos failed (error {Error}) moving live window to {Monitor}",
                        Marshal.GetLastWin32Error(), monitor);
                }
            }

            GetWindowRect(hwnd, out var placed);
            Log.Information("Live window moved to monitor {Monitor}; window now at ({Left},{Top}) {Width}x{Height}",
                monitor, placed.left, placed.top, placed.right - placed.left, placed.bottom - placed.top);

            // Maximize goes to whichever monitor holds most of the window, so check it is really there first.
            if (monitor.Handle != IntPtr.Zero && MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) != monitor.Handle)
            {
                Log.Warning("Live window is not on the chosen monitor {Monitor} after moving; retrying once", monitor);
                SetWindowPos(hwnd, IntPtr.Zero, monitor.Left, monitor.Top, monitor.Width, monitor.Height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }

            // Never maximize a window that is not on the projector: it would fill the operator's screen.
            var beforeMaximize = VerifyPlacement(window, monitor, operatorMonitor);
            if (!beforeMaximize.Success)
                return beforeMaximize;

            window.WindowState = WindowState.Maximized;
            return VerifyPlacement(window, monitor, operatorMonitor);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error positioning window on monitor");
            return PlacementResult.Fail($"Error positioning the output: {ex.Message}");
        }
    }

    /// <summary>Checks that the window really is on <paramref name="monitor"/> and not covering the operator's screen.</summary>
    public PlacementResult VerifyPlacement(Window window, MonitorBounds monitor, MonitorBounds? operatorMonitor)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return PlacementResult.Fail("Live window has no handle");

            if (monitor.Handle != IntPtr.Zero && MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) != monitor.Handle)
            {
                var at = GetWindowPixelRect(window);
                var where = at == null ? "position unknown" : $"({at.Value.Left},{at.Value.Top}) {at.Value.Width}x{at.Value.Height}";
                return PlacementResult.Fail($"Live window is not on {monitor}; it is at {where}, {window.WindowState}");
            }

            var rect = GetWindowPixelRect(window);
            if (rect == null)
                return PlacementResult.Fail("Could not read the live window position");

            if (!DisplaySelection.IsPlacementAcceptable(rect.Value, monitor, operatorMonitor))
                return PlacementResult.Fail(
                    $"Live window at ({rect.Value.Left},{rect.Value.Top}) {rect.Value.Width}x{rect.Value.Height} does not fit {monitor}");

            return PlacementResult.Ok();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error verifying live window placement");
            return PlacementResult.Fail($"Error verifying placement: {ex.Message}");
        }
    }

    /// <summary>Returns the leftmost or rightmost monitor on the desktop.</summary>
    public static MonitorBounds PickBySide(IReadOnlyList<MonitorBounds> monitors, string side)
    {
        // Ordered by the Right *coordinate*: smallest = leftmost on screen, largest = rightmost.
        return side == "Left"
            ? monitors.OrderBy(m => m.Right).First()
            : monitors.OrderByDescending(m => m.Right).First();
    }
}
