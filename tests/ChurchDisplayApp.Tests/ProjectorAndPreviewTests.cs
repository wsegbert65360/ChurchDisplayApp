using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

/// <summary>Phase 2 task 9: choosing among several displays, and what the picker shows.</summary>
public class DisplayArrangementTests
{
    private static int _nextHandle = 5000;

    private static MonitorService.MonitorBounds M(int left, int top, int width = 1920, int height = 1080,
        bool primary = false, string? id = null, string? device = null) =>
        new()
        {
            Left = left, Top = top, Right = left + width, Bottom = top + height,
            IsPrimary = primary, Handle = new IntPtr(Interlocked.Increment(ref _nextHandle)),
            MonitorId = id, DeviceName = device
        };

    [Fact]
    public void The_middle_of_three_displays_can_be_chosen_and_is_found_again()
    {
        var left = M(-1920, 0, id: "left", device: @"\\.\DISPLAY2");
        var op = M(0, 0, primary: true, id: "op", device: @"\\.\DISPLAY1");
        var right = M(1920, 0, id: "right", device: @"\\.\DISPLAY3");
        // Controls on the rightmost screen, so the middle one (the Windows primary) is a candidate.
        var monitors = new[] { left, op, right };

        var unsaved = DisplaySelection.Resolve(monitors, right, new SavedProjector(null, null, null, 0));
        Assert.Equal(ProjectorResolution.NeedsOperatorChoice, unsaved.Resolution);
        Assert.Contains(op, unsaved.Candidates);
        Assert.Contains(left, unsaved.Candidates);
        Assert.DoesNotContain(right, unsaved.Candidates);

        // Operator picks the middle screen: it is saved by hardware ID and found on the next start.
        var saved = new SavedProjector("op", @"\\.\DISPLAY1", "Right", 3);
        var again = DisplaySelection.Resolve(monitors, right, saved);
        Assert.Equal(ProjectorResolution.SavedIdentity, again.Resolution);
        Assert.Same(op, again.Monitor);
    }

    [Fact]
    public void Cancelling_the_picker_keeps_the_previous_projector()
    {
        // The dialog writes settings only on a selection, so after a cancel the same saved value is resolved.
        var op = M(0, 0, primary: true, id: "op");
        var a = M(1920, 0, id: "a");
        var b = M(3840, 0, id: "b");
        var saved = new SavedProjector("b", null, "Right", 3);

        var before = DisplaySelection.Resolve(new[] { op, a, b }, op, saved);
        var afterCancel = DisplaySelection.Resolve(new[] { op, a, b }, op, saved);

        Assert.Same(b, before.Monitor);
        Assert.Same(b, afterCancel.Monitor);
    }

    [Fact]
    public void Projector_above_the_primary_display_is_found_and_accepted()
    {
        var op = M(0, 0, primary: true);
        var pj = M(0, -1080);
        var choice = DisplaySelection.Resolve(new[] { op, pj }, op, new SavedProjector(null, null, null, 0));

        Assert.Same(pj, choice.Monitor);
        Assert.True(DisplaySelection.IsPlacementAcceptable(new PixelRect(0, -1080, 1920, 0), pj, op));
        Assert.Equal("above this screen", DisplaySelection.RelativePosition(pj, op));
    }

    [Fact]
    public void Picker_shows_resolution_and_primary_status()
    {
        Assert.Equal("1920 × 1080 · Windows main display", DisplaySelection.MonitorDetails(M(0, 0, primary: true)));
        Assert.Equal("1280 × 720", DisplaySelection.MonitorDetails(M(1920, 0, 1280, 720)));
    }

    [Theory]
    [InlineData(@"\\.\DISPLAY2", 2)]
    [InlineData(@"\\.\DISPLAY12", 12)]
    [InlineData(@"\\.\DISPLAY", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Windows_display_number_is_read_from_the_device_name(string? device, int? expected) =>
        Assert.Equal(expected, DisplaySelection.WindowsDisplayNumber(device));
}

/// <summary>Phase 2 task 7: a window that is not on the projector is never accepted (so it is never shown).</summary>
public class PlacementFailureTests
{
    private static MonitorService.MonitorBounds M(int left, int top, int width = 1920, int height = 1080) =>
        new() { Left = left, Top = top, Right = left + width, Bottom = top + height, Handle = IntPtr.Zero };

    [Fact]
    public void A_hidden_window_left_on_the_operator_screen_fails_the_pre_show_check()
    {
        var op = M(0, 0);
        var pj = M(1920, 0);
        // SetWindowPos did not take effect: the window is still where WPF created it.
        Assert.False(DisplaySelection.IsPlacementAcceptable(new PixelRect(100, 100, 1124, 868), pj, op));
    }

    [Fact]
    public void A_window_straddling_both_screens_fails()
    {
        var op = M(0, 0);
        var pj = M(1920, 0);
        Assert.False(DisplaySelection.IsPlacementAcceptable(new PixelRect(1000, 0, 2920, 1080), pj, op));
    }

    [Fact]
    public void Mixed_scaling_projector_with_exact_pixel_bounds_passes()
    {
        var op = M(0, 0, 3840, 2160);   // 4K at 150%
        var pj = M(3840, 0, 1280, 720); // 720p at 100%
        Assert.True(DisplaySelection.IsPlacementAcceptable(new PixelRect(3840, 0, 5120, 720), pj, op));
    }

    [Fact]
    public void Zero_size_window_fails() =>
        Assert.False(DisplaySelection.IsPlacementAcceptable(new PixelRect(1920, 0, 1920, 0), M(1920, 0), M(0, 0)));
}

/// <summary>Phase 2 task 8: snapshots that finish after the output changed are never published.</summary>
public class PreviewSnapshotKeyTests
{
    private static readonly object WindowA = new();
    private static readonly object WindowB = new();

    private static PreviewSnapshotKey Key(object? window = null, ProjectorStatus status = ProjectorStatus.Connected,
        string? path = @"C:\media\video.mp4", int version = 3, long? session = 7, bool showing = true) =>
        new(window ?? WindowA, status, path, version, session, showing);

    [Fact]
    public void Unchanged_output_publishes_the_snapshot() =>
        Assert.True(PreviewSnapshotKey.StillCurrent(Key(), Key()));

    [Fact]
    public void Path_comparison_ignores_case() =>
        Assert.True(PreviewSnapshotKey.StillCurrent(Key(), Key(path: @"c:\MEDIA\Video.MP4")));

    [Fact]
    public void Video_to_image_while_pending_is_rejected() =>
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(path: @"C:\media\slide.png", version: 4, session: null)));

    [Fact]
    public void Video_to_audio_while_pending_is_rejected() =>
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(path: @"C:\media\hymn.mp3", version: 4, session: 8)));

    [Fact]
    public void Blank_while_pending_is_rejected() =>
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(version: 4, showing: false)));

    [Fact]
    public void Blank_then_resume_of_the_same_video_is_still_rejected()
    {
        // Same path and session, but Blank bumped the content version: the frame predates the blank.
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(version: 4)));
    }

    [Fact]
    public void Restarting_the_same_file_is_rejected() =>
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(version: 4, session: 8)));

    [Fact]
    public void Window_recreated_while_pending_is_rejected() =>
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(window: WindowB)));

    [Fact]
    public void Disconnect_or_hide_while_pending_is_rejected()
    {
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(status: ProjectorStatus.Disconnected)));
        Assert.False(PreviewSnapshotKey.StillCurrent(Key(), Key(status: ProjectorStatus.Hidden)));
    }
}
