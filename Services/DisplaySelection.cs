namespace ChurchDisplayApp.Services;

/// <summary>How the projector monitor was (or was not) found.</summary>
public enum ProjectorResolution
{
    /// <summary>Matched the saved persistent display identity.</summary>
    SavedIdentity,
    /// <summary>Matched the saved Windows device name (identity not available).</summary>
    SavedDeviceName,
    /// <summary>Exactly one monitor other than the operator's exists and nothing was saved yet.</summary>
    OnlySecondary,
    /// <summary>The legacy Left/Right preference picked one monitor unambiguously.</summary>
    LegacySide,
    /// <summary>Several monitors could be the projector; the operator has to choose.</summary>
    NeedsOperatorChoice,
    /// <summary>The previously identified projector is not connected. No other monitor is substituted.</summary>
    SavedProjectorMissing,
    /// <summary>Only the operator's monitor is connected (or Windows is in Duplicate mode).</summary>
    NoSecondaryMonitor,
    /// <summary>The saved projector is the monitor the operator's controls are on.</summary>
    ProjectorIsOperatorMonitor
}

public sealed record ProjectorChoice(
    ProjectorResolution Resolution,
    MonitorService.MonitorBounds? Monitor,
    IReadOnlyList<MonitorService.MonitorBounds> Candidates)
{
    public bool HasMonitor => Monitor != null;

    /// <summary>
    /// True when the chosen monitor's identity should be written to settings. Never for a device-name match:
    /// the name may now belong to a different monitor, and saving it would make the guess permanent. Likewise
    /// an automatic pick is saved only once Windows reports the monitor's hardware ID; until then it is used
    /// for this session and tried again on the next resolve.
    /// </summary>
    public bool ShouldSaveIdentity =>
        (Resolution is ProjectorResolution.OnlySecondary or ProjectorResolution.LegacySide)
        && !string.IsNullOrEmpty(Monitor?.MonitorId);
}

/// <summary>The saved projector preference, detached from <see cref="AppSettings"/> so it can be tested.</summary>
public sealed record SavedProjector(string? MonitorId, string? DeviceName, string? Side, int MonitorCount)
{
    public static SavedProjector From(AppSettings s) =>
        new(s.DisplayMonitorId, s.DisplayMonitorDeviceName, s.DisplayMonitorSide, s.DisplayMonitorCount);

    public bool HasIdentity => !string.IsNullOrEmpty(MonitorId) || !string.IsNullOrEmpty(DeviceName);
}

/// <summary>
/// Pure decisions about which monitor carries the projector output and whether a placed window is safe.
/// Nothing here touches Win32 or WPF, so every rule can be tested without physical monitors.
/// </summary>
public static class DisplaySelection
{
    /// <summary>True when the two entries describe the same physical monitor.</summary>
    public static bool SameMonitor(MonitorService.MonitorBounds a, MonitorService.MonitorBounds b)
    {
        if (a.Handle != IntPtr.Zero && b.Handle != IntPtr.Zero)
            return a.Handle == b.Handle;
        if (!string.IsNullOrEmpty(a.DeviceName) && !string.IsNullOrEmpty(b.DeviceName))
            return string.Equals(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase);
        return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
    }

    /// <summary>Every connected monitor except the one holding the operator's controls.</summary>
    public static List<MonitorService.MonitorBounds> EligibleMonitors(
        IReadOnlyList<MonitorService.MonitorBounds> monitors, MonitorService.MonitorBounds? operatorMonitor)
    {
        // Without knowing the operator's monitor, assume the controls are on the Windows primary display.
        var op = operatorMonitor ?? monitors.FirstOrDefault(m => m.IsPrimary);
        return op == null ? monitors.ToList() : monitors.Where(m => !SameMonitor(m, op)).ToList();
    }

    /// <summary>
    /// Finds the projector. Order: saved hardware ID (if one is saved, nothing else is ever substituted),
    /// saved device name (only for a projector saved without a hardware ID),
    /// the only other monitor (when nothing was saved), the legacy Left/Right preference when unambiguous,
    /// otherwise the operator must choose. A missing saved projector is never replaced by another monitor.
    /// </summary>
    public static ProjectorChoice Resolve(
        IReadOnlyList<MonitorService.MonitorBounds> monitors,
        MonitorService.MonitorBounds? operatorMonitor,
        SavedProjector saved)
    {
        var eligible = EligibleMonitors(monitors, operatorMonitor);
        var op = operatorMonitor ?? monitors.FirstOrDefault(m => m.IsPrimary);
        bool IsOperator(MonitorService.MonitorBounds m) => op != null && SameMonitor(m, op);

        // 1. Saved persistent identity. Once a hardware ID is saved, only that ID is trusted: a device name
        // such as \\.\DISPLAY2 can be handed to a different monitor after an HDMI change, so if Windows does
        // not report the saved ID right now the projector counts as missing until it does, or until the
        // operator chooses a monitor explicitly.
        if (!string.IsNullOrEmpty(saved.MonitorId))
        {
            var match = monitors.FirstOrDefault(m =>
                string.Equals(m.MonitorId, saved.MonitorId, StringComparison.OrdinalIgnoreCase));

            if (match == null)
                return new(ProjectorResolution.SavedProjectorMissing, null, eligible);
            if (IsOperator(match))
                return new(ProjectorResolution.ProjectorIsOperatorMonitor, null, eligible);
            return new(ProjectorResolution.SavedIdentity, match, eligible);
        }

        // 2. Saved device name: only for a projector that never had a hardware ID (Windows could not report
        // one when it was chosen). Used for this session but never saved as a new selection.
        if (!string.IsNullOrEmpty(saved.DeviceName))
        {
            var match = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, saved.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return new(ProjectorResolution.SavedProjectorMissing, null, eligible);
            if (IsOperator(match))
                return new(ProjectorResolution.ProjectorIsOperatorMonitor, null, eligible);
            return new(ProjectorResolution.SavedDeviceName, match, eligible);
        }

        if (eligible.Count == 0)
            return new(ProjectorResolution.NoSecondaryMonitor, null, eligible);

        // 3. Nothing saved by identity: the only other monitor is the projector.
        if (eligible.Count == 1)
            return new(ProjectorResolution.OnlySecondary, eligible[0], eligible);

        // 4. Legacy Left/Right, only when it picks one monitor without doubt.
        if (saved.Side is "Left" or "Right" && saved.MonitorCount == monitors.Count)
        {
            var picked = MonitorService.PickBySide(monitors, saved.Side);
            var tied = monitors.Count(m => m.Right == picked.Right) > 1;
            if (!tied && !IsOperator(picked))
                return new(ProjectorResolution.LegacySide, picked, eligible);
        }

        // 5. Several candidates remain.
        return new(ProjectorResolution.NeedsOperatorChoice, null, eligible);
    }

    /// <summary>Plain-English reason shown to the operator when there is no projector to use.</summary>
    public static string Describe(ProjectorResolution resolution) => resolution switch
    {
        ProjectorResolution.SavedProjectorMissing =>
            "Projector not connected. Waiting for it to come back. If it is connected, right-click SHOW / HIDE DISPLAY to choose it.",
        ProjectorResolution.NoSecondaryMonitor => "Only one screen is connected, so the projector output is hidden.",
        ProjectorResolution.ProjectorIsOperatorMonitor =>
            "The saved projector is the screen these controls are on. Right-click SHOW / HIDE DISPLAY to choose the projector.",
        ProjectorResolution.NeedsOperatorChoice =>
            "Several screens are connected. Right-click SHOW / HIDE DISPLAY to choose the projector.",
        _ => "Projector connected."
    };

    /// <summary>
    /// True when a window at <paramref name="window"/> sits on <paramref name="target"/> and leaves the operator's
    /// screen essentially uncovered. All rectangles are in physical screen pixels.
    /// </summary>
    public static bool IsPlacementAcceptable(
        PixelRect window, MonitorService.MonitorBounds target, MonitorService.MonitorBounds? operatorMonitor)
    {
        if (window.Width <= 0 || window.Height <= 0)
            return false;

        var targetRect = PixelRect.Of(target);

        // The window's centre must be on the projector.
        var cx = window.Left + window.Width / 2;
        var cy = window.Top + window.Height / 2;
        if (!targetRect.Contains(cx, cy))
            return false;

        // Most of the window must be on the projector (a maximized borderless window may overhang by a few pixels).
        if (PixelRect.IntersectionArea(window, targetRect) < 0.9 * window.Area)
            return false;

        // It must not cover more than a thin strip of the operator's screen.
        if (operatorMonitor != null && !SameMonitor(operatorMonitor, target))
        {
            var opRect = PixelRect.Of(operatorMonitor);
            if (PixelRect.IntersectionArea(window, opRect) > 0.02 * opRect.Area)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Describes where <paramref name="monitor"/> is relative to the operator's screen, e.g. "right of this screen".
    /// </summary>
    public static string RelativePosition(MonitorService.MonitorBounds monitor, MonitorService.MonitorBounds? operatorMonitor)
    {
        if (operatorMonitor == null) return monitor.IsPrimary ? "Windows main display" : "";
        if (SameMonitor(monitor, operatorMonitor)) return "this screen (controls)";

        var dx = (monitor.Left + monitor.Right) / 2.0 - (operatorMonitor.Left + operatorMonitor.Right) / 2.0;
        var dy = (monitor.Top + monitor.Bottom) / 2.0 - (operatorMonitor.Top + operatorMonitor.Bottom) / 2.0;
        if (Math.Abs(dx) >= Math.Abs(dy))
            return dx < 0 ? "left of this screen" : "right of this screen";
        return dy < 0 ? "above this screen" : "below this screen";
    }

    /// <summary>Resolution and primary status for the monitor picker, e.g. "1920 × 1080 · Windows main display".</summary>
    public static string MonitorDetails(MonitorService.MonitorBounds monitor) =>
        monitor.IsPrimary ? $"{monitor.Width} × {monitor.Height} · Windows main display" : $"{monitor.Width} × {monitor.Height}";

    /// <summary>
    /// The number Windows uses in the device name (\\.\DISPLAY2 → 2), or null when there is none.
    /// Shown only as a hint: Windows Settings may number screens differently.
    /// </summary>
    public static int? WindowsDisplayNumber(string? deviceName)
    {
        if (string.IsNullOrEmpty(deviceName)) return null;
        var i = deviceName.Length;
        while (i > 0 && char.IsDigit(deviceName[i - 1])) i--;
        return i < deviceName.Length && int.TryParse(deviceName.AsSpan(i), out var n) ? n : null;
    }

    /// <summary>"Left" or "Right" for the legacy setting, from the projector's position against the operator's screen.</summary>
    public static string LegacySide(MonitorService.MonitorBounds projector, IReadOnlyList<MonitorService.MonitorBounds> monitors)
    {
        // Matches PickBySide: the projector is "Left" only if it is the leftmost monitor by Right coordinate.
        var leftmost = MonitorService.PickBySide(monitors, "Left");
        return SameMonitor(leftmost, projector) ? "Left" : "Right";
    }
}

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public long Area => Width <= 0 || Height <= 0 ? 0 : (long)Width * Height;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public static PixelRect Of(MonitorService.MonitorBounds m) => new(m.Left, m.Top, m.Right, m.Bottom);

    public static long IntersectionArea(PixelRect a, PixelRect b)
    {
        var w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        var h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w <= 0 || h <= 0 ? 0 : (long)w * h;
    }
}
