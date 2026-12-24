using System.Text.Json;
using System.Windows;
using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

public class DisplaySelectionTests
{
    private static int _nextHandle = 100;

    private static MonitorService.MonitorBounds M(int left, int top, int width = 1920, int height = 1080,
        bool primary = false, string? id = null, string? device = null) =>
        new()
        {
            Left = left, Top = top, Right = left + width, Bottom = top + height,
            IsPrimary = primary, Handle = new IntPtr(Interlocked.Increment(ref _nextHandle)),
            MonitorId = id, DeviceName = device
        };

    private static readonly SavedProjector Nothing = new(null, null, null, 0);

    [Fact]
    public void Single_monitor_never_gets_the_output()
    {
        var only = M(0, 0, primary: true);
        var choice = DisplaySelection.Resolve(new[] { only }, only, Nothing);

        Assert.Equal(ProjectorResolution.NoSecondaryMonitor, choice.Resolution);
        Assert.Null(choice.Monitor);
    }

    [Fact]
    public void Single_monitor_with_a_saved_projector_reports_it_missing()
    {
        var only = M(0, 0, primary: true, id: "op");
        var choice = DisplaySelection.Resolve(new[] { only }, only, new SavedProjector("pj", @"\\.\DISPLAY2", "Right", 2));

        Assert.Equal(ProjectorResolution.SavedProjectorMissing, choice.Resolution);
        Assert.Null(choice.Monitor);
    }

    [Fact]
    public void Projector_on_the_right_is_found()
    {
        var op = M(0, 0, primary: true, id: "op");
        var pj = M(1920, 0, id: "pj");
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, Nothing);

        Assert.Equal(ProjectorResolution.OnlySecondary, choice.Resolution);
        Assert.Same(pj, choice.Monitor);
        Assert.True(choice.ShouldSaveIdentity);
    }

    [Fact]
    public void Automatic_pick_without_a_hardware_id_is_used_but_not_saved()
    {
        // Review finding: saving only \\.\DISPLAY2 here would make a device-name guess permanent.
        var op = M(0, 0, primary: true, device: @"\\.\DISPLAY1");
        var pj = M(1920, 0, device: @"\\.\DISPLAY2");
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, Nothing);

        Assert.Equal(ProjectorResolution.OnlySecondary, choice.Resolution);
        Assert.Same(pj, choice.Monitor);
        Assert.False(choice.ShouldSaveIdentity);
    }

    [Fact]
    public void Projector_on_the_left_with_negative_coordinates_is_found()
    {
        var op = M(0, 0, primary: true);
        var pj = M(-1280, 0, 1280, 720);
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, Nothing);

        Assert.Same(pj, choice.Monitor);
        Assert.Equal("left of this screen", DisplaySelection.RelativePosition(pj, op));
        Assert.Equal("Left", DisplaySelection.LegacySide(pj, new[] { op, pj }));
    }

    [Fact]
    public void Projector_that_is_the_Windows_primary_works_when_controls_are_elsewhere()
    {
        var pj = M(0, 0, primary: true);
        var op = M(1920, 0);
        var choice = DisplaySelection.Resolve(new[] { pj, op }, op, Nothing);

        Assert.Same(pj, choice.Monitor);
    }

    [Fact]
    public void Vertically_stacked_projector_is_found()
    {
        var op = M(0, 0, primary: true);
        var pj = M(0, -1080);
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, Nothing);

        Assert.Same(pj, choice.Monitor);
        Assert.Equal("above this screen", DisplaySelection.RelativePosition(pj, op));
    }

    [Fact]
    public void Three_monitors_with_nothing_saved_ask_the_operator()
    {
        var op = M(0, 0, primary: true);
        var a = M(1920, 0);
        var b = M(-1920, 0);
        var choice = DisplaySelection.Resolve(new[] { op, a, b }, op, Nothing);

        Assert.Equal(ProjectorResolution.NeedsOperatorChoice, choice.Resolution);
        Assert.Null(choice.Monitor);
        Assert.Equal(2, choice.Candidates.Count);
        Assert.DoesNotContain(op, choice.Candidates);
    }

    [Fact]
    public void Saved_identity_survives_rearranging_and_renumbered_displays()
    {
        // Before: projector was DISPLAY2 on the right. After: Windows moved it left and renamed it DISPLAY3.
        var op = M(0, 0, primary: true, id: "op", device: @"\\.\DISPLAY1");
        var other = M(1920, 0, id: "tv", device: @"\\.\DISPLAY2");
        var pj = M(-1920, 0, id: "pj", device: @"\\.\DISPLAY3");
        var saved = new SavedProjector("pj", @"\\.\DISPLAY2", "Right", 3);

        var choice = DisplaySelection.Resolve(new[] { op, other, pj }, op, saved);

        Assert.Equal(ProjectorResolution.SavedIdentity, choice.Resolution);
        Assert.Same(pj, choice.Monitor);
    }

    [Fact]
    public void Missing_saved_projector_is_never_replaced_by_another_monitor()
    {
        var op = M(0, 0, primary: true, id: "op", device: @"\\.\DISPLAY1");
        var tv = M(1920, 0, id: "tv", device: @"\\.\DISPLAY2"); // has the projector's old device name
        var saved = new SavedProjector("pj", @"\\.\DISPLAY2", "Right", 2);

        var choice = DisplaySelection.Resolve(new[] { op, tv }, op, saved);

        Assert.Equal(ProjectorResolution.SavedProjectorMissing, choice.Resolution);
        Assert.Null(choice.Monitor);
    }

    [Fact]
    public void Saved_projector_on_the_operator_screen_is_refused()
    {
        var op = M(0, 0, primary: true, id: "pj");
        var other = M(1920, 0, id: "tv");
        var choice = DisplaySelection.Resolve(new[] { op, other }, op, new SavedProjector("pj", null, null, 0));

        Assert.Equal(ProjectorResolution.ProjectorIsOperatorMonitor, choice.Resolution);
        Assert.Null(choice.Monitor);
    }

    [Fact]
    public void Device_name_is_used_only_for_a_projector_saved_without_a_hardware_id()
    {
        var op = M(0, 0, primary: true, device: @"\\.\DISPLAY1");
        var a = M(1920, 0, device: @"\\.\DISPLAY2");
        var b = M(3840, 0, device: @"\\.\DISPLAY3");
        var choice = DisplaySelection.Resolve(new[] { op, a, b }, op, new SavedProjector(null, @"\\.\DISPLAY3", null, 0));

        Assert.Equal(ProjectorResolution.SavedDeviceName, choice.Resolution);
        Assert.Same(b, choice.Monitor);
        // A name match is a guess, so it is used but never saved as the projector.
        Assert.False(choice.ShouldSaveIdentity);
    }

    [Fact]
    public void Saved_hardware_id_is_not_replaced_by_a_device_name_when_windows_reports_no_ids()
    {
        // Review finding: after an HDMI change Windows reported no hardware IDs, and DISPLAY2 now belongs to
        // the TV, not the projector. The output must wait, not go to the TV.
        var op = M(0, 0, primary: true, device: @"\\.\DISPLAY1");
        var tv = M(1920, 0, device: @"\\.\DISPLAY2");
        var saved = new SavedProjector("pj", @"\\.\DISPLAY2", "Right", 2);

        var choice = DisplaySelection.Resolve(new[] { op, tv }, op, saved);

        Assert.Equal(ProjectorResolution.SavedProjectorMissing, choice.Resolution);
        Assert.Null(choice.Monitor);
        Assert.False(choice.ShouldSaveIdentity);
    }

    [Fact]
    public void Saved_hardware_id_is_not_replaced_when_only_that_monitor_lacks_an_id()
    {
        // Other monitors report IDs; the monitor now named DISPLAY2 does not. Still no substitution.
        var op = M(0, 0, primary: true, id: "op", device: @"\\.\DISPLAY1");
        var unknown = M(1920, 0, device: @"\\.\DISPLAY2");
        var saved = new SavedProjector("pj", @"\\.\DISPLAY2", "Right", 2);

        var choice = DisplaySelection.Resolve(new[] { op, unknown }, op, saved);

        Assert.Equal(ProjectorResolution.SavedProjectorMissing, choice.Resolution);
        Assert.Null(choice.Monitor);
    }

    [Fact]
    public void Saved_hardware_id_matches_again_once_windows_reports_it()
    {
        var op = M(0, 0, primary: true, id: "op", device: @"\\.\DISPLAY1");
        var pj = M(1920, 0, id: "pj", device: @"\\.\DISPLAY5");
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, new SavedProjector("pj", @"\\.\DISPLAY2", "Right", 2));

        Assert.Equal(ProjectorResolution.SavedIdentity, choice.Resolution);
        Assert.Same(pj, choice.Monitor);
    }

    [Fact]
    public void Legacy_side_setting_still_works_with_two_monitors()
    {
        // Settings from 1.4.x: only Left/Right and the count.
        var op = M(0, 0, primary: true, id: "op");
        var pj = M(-1920, 0, id: "pj");
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, new SavedProjector(null, null, "Left", 2));

        Assert.Same(pj, choice.Monitor);
        Assert.True(choice.ShouldSaveIdentity);
    }

    [Fact]
    public void Legacy_side_picks_among_three_only_when_the_count_matches()
    {
        var op = M(0, 0, primary: true);
        var right = M(1920, 0);
        var left = M(-1920, 0);
        var monitors = new[] { op, right, left };

        var same = DisplaySelection.Resolve(monitors, op, new SavedProjector(null, null, "Right", 3));
        Assert.Equal(ProjectorResolution.LegacySide, same.Resolution);
        Assert.Same(right, same.Monitor);

        var changed = DisplaySelection.Resolve(monitors, op, new SavedProjector(null, null, "Right", 2));
        Assert.Equal(ProjectorResolution.NeedsOperatorChoice, changed.Resolution);
    }

    [Fact]
    public void Legacy_side_never_picks_the_operator_screen()
    {
        // Controls are on the rightmost screen; "Right" would mean the operator's own screen.
        var a = M(0, 0, primary: true);
        var b = M(1920, 0);
        var op = M(3840, 0);
        var choice = DisplaySelection.Resolve(new[] { a, b, op }, op, new SavedProjector(null, null, "Right", 3));

        Assert.Equal(ProjectorResolution.NeedsOperatorChoice, choice.Resolution);
    }

    [Fact]
    public void Operator_monitor_is_excluded_even_when_it_is_not_primary()
    {
        var primary = M(0, 0, primary: true);
        var op = M(1920, 0);
        var eligible = DisplaySelection.EligibleMonitors(new[] { primary, op }, op);

        Assert.Single(eligible);
        Assert.Same(primary, eligible[0]);
    }

    [Fact]
    public void Placement_on_the_projector_is_accepted_and_on_the_operator_screen_rejected()
    {
        var op = M(0, 0, primary: true);
        var pj = M(1920, 0, 1280, 720);

        Assert.True(DisplaySelection.IsPlacementAcceptable(new PixelRect(1920, 0, 3200, 720), pj, op));
        // A few pixels of overhang (borderless maximize) is fine.
        Assert.True(DisplaySelection.IsPlacementAcceptable(new PixelRect(1916, -4, 3204, 724), pj, op));
        // Maximized on the operator's screen: the failure this phase prevents.
        Assert.False(DisplaySelection.IsPlacementAcceptable(new PixelRect(0, 0, 1920, 1080), pj, op));
        // Straddling both screens.
        Assert.False(DisplaySelection.IsPlacementAcceptable(new PixelRect(1000, 0, 2920, 1080), pj, op));
        // No size.
        Assert.False(DisplaySelection.IsPlacementAcceptable(new PixelRect(1920, 0, 1920, 0), pj, op));
    }

    [Fact]
    public void Placement_works_for_mixed_resolution_and_negative_coordinates()
    {
        var op = M(0, 0, 3840, 2160, primary: true);
        var pj = M(-1920, 1080);
        Assert.True(DisplaySelection.IsPlacementAcceptable(new PixelRect(-1920, 1080, 0, 2160), pj, op));
    }

    [Fact]
    public void Positioning_refuses_the_operator_screen_and_disconnected_monitors()
    {
        RunSta(() =>
        {
            var op = M(0, 0, primary: true);
            var pj = M(1920, 0);
            var gone = M(-1920, 0);
            var service = new MonitorService();
            var window = new Window();

            var onOperator = service.PositionWindowOnMonitor(window, op, op, new[] { op, pj });
            Assert.False(onOperator.Success);

            var missing = service.PositionWindowOnMonitor(window, gone, op, new[] { op, pj });
            Assert.False(missing.Success);

            // Refused before touching the window: it was never given a handle or maximized.
            Assert.Equal(WindowState.Normal, window.WindowState);
            window.Close();
        });
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
            throw new Xunit.Sdk.XunitException($"STA test failed: {failure}");
    }
}

public class DisplaySettingsCompatibilityTests
{
    [Fact]
    public void Settings_from_older_versions_load_without_the_new_fields()
    {
        var oldJson = """{"DisplayMonitorSide":"Right","DisplayMonitorCount":2}""";
        var s = JsonSerializer.Deserialize<AppSettings>(oldJson)!;

        Assert.Equal("Right", s.DisplayMonitorSide);
        Assert.Equal(2, s.DisplayMonitorCount);
        Assert.Null(s.DisplayMonitorId);
        Assert.Null(s.DisplayMonitorDeviceName);
    }

    [Fact]
    public void New_fields_round_trip_and_are_omitted_when_unset()
    {
        var empty = JsonSerializer.Serialize(new AppSettings());
        Assert.DoesNotContain("DisplayMonitorId", empty);

        var s = new AppSettings { DisplayMonitorId = @"\\?\DISPLAY#EPS1234#1", DisplayMonitorDeviceName = @"\\.\DISPLAY2" };
        var back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s))!;
        Assert.Equal(s.DisplayMonitorId, back.DisplayMonitorId);
        Assert.Equal(s.DisplayMonitorDeviceName, back.DisplayMonitorDeviceName);
    }
}
