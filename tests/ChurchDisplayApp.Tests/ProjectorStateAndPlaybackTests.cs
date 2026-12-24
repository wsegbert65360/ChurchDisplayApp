using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

public class ProjectorStatusTests
{
    private static ProjectorStatus S(bool wanted = true, bool visible = true, bool content = true,
        bool test = false, ProjectorLink link = ProjectorLink.Connected) =>
        ProjectorDisplayState.Compute(wanted, visible, content, test, link);

    [Fact]
    public void Media_on_the_projector_is_connected() => Assert.Equal(ProjectorStatus.Connected, S());

    [Fact]
    public void Black_output_on_the_projector_is_blanked() =>
        Assert.Equal(ProjectorStatus.Blanked, S(content: false));

    [Fact]
    public void Intentional_hide_wins_over_every_link_state()
    {
        foreach (var link in Enum.GetValues<ProjectorLink>())
            Assert.Equal(ProjectorStatus.Hidden, S(wanted: false, visible: false, link: link));
    }

    [Fact]
    public void Reconnection_runs_disconnected_then_reconnecting_then_connected()
    {
        // HDMI pulled during a video: output hidden, link disconnected.
        Assert.Equal(ProjectorStatus.Disconnected, S(visible: false, link: ProjectorLink.Disconnected));
        // Cable back in, recovery in progress.
        Assert.Equal(ProjectorStatus.Reconnecting, S(visible: false, link: ProjectorLink.Reconnecting));
        // Placed and verified again.
        Assert.Equal(ProjectorStatus.Connected, S(link: ProjectorLink.Connected));
    }

    [Fact]
    public void Blanked_state_is_preserved_across_a_reconnect()
    {
        // The output was blanked before the disconnect; after recovery it is still black, not "connected".
        Assert.Equal(ProjectorStatus.Disconnected, S(visible: false, content: false, link: ProjectorLink.Disconnected));
        Assert.Equal(ProjectorStatus.Blanked, S(content: false, link: ProjectorLink.Connected));
    }

    [Fact]
    public void Wanted_but_not_visible_is_never_reported_as_connected() =>
        Assert.Equal(ProjectorStatus.Reconnecting, S(visible: false, link: ProjectorLink.Connected));

    [Fact]
    public void Errors_and_test_window_are_reported()
    {
        Assert.Equal(ProjectorStatus.Error, S(visible: false, link: ProjectorLink.Error));
        Assert.Equal(ProjectorStatus.TestWindow, S(test: true, link: ProjectorLink.Disconnected));
    }

    [Fact]
    public void Indicator_text_includes_resolution_only_when_connected()
    {
        Assert.Equal("Projector Connected · 1920 × 1080", ProjectorDisplayState.Describe(ProjectorStatus.Connected, 1920, 1080));
        Assert.Equal("Projector Disconnected", ProjectorDisplayState.Describe(ProjectorStatus.Disconnected, 1920, 1080));
    }

    [Fact]
    public void Preview_label_says_preview_only_whenever_the_congregation_cannot_see_it()
    {
        foreach (var s in new[] { ProjectorStatus.Hidden, ProjectorStatus.Disconnected, ProjectorStatus.Reconnecting, ProjectorStatus.Error })
            Assert.StartsWith("Preview Only", ProjectorDisplayState.PreviewLabel(s));
        Assert.Equal("Live Output Preview", ProjectorDisplayState.PreviewLabel(ProjectorStatus.Connected));
    }

    [Fact]
    public void Display_stays_awake_only_while_output_is_on_the_projector()
    {
        var state = new ProjectorDisplayState();
        state.Update(ProjectorStatus.Blanked, 1920, 1080);
        Assert.True(state.OutputOnProjector); // black screen during a prayer still keeps the display on
        state.Update(ProjectorStatus.Hidden, null, null);
        Assert.False(state.OutputOnProjector);
        state.Update(ProjectorStatus.Disconnected, null, null);
        Assert.False(state.OutputOnProjector);
    }

    [Fact]
    public void Changed_fires_only_on_real_changes()
    {
        var state = new ProjectorDisplayState();
        var count = 0;
        state.Changed += (s, e) => count++;
        state.Update(ProjectorStatus.Connected, 1920, 1080);
        state.Update(ProjectorStatus.Connected, 1920, 1080);
        state.Update(ProjectorStatus.Connected, 1280, 720);
        Assert.Equal(2, count);
    }
}

public class DisplayPowerServiceTests
{
    private sealed class FakeNative
    {
        public readonly List<(uint Flags, int ThreadId)> Calls = new();
        public uint Result = 1;
        public uint Call(uint flags)
        {
            lock (Calls) Calls.Add((flags, Environment.CurrentManagedThreadId));
            return Result;
        }
    }

    private static void WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until)
            Thread.Sleep(10);
        Assert.True(condition());
    }

    [Fact]
    public void Requests_and_releases_happen_on_the_same_persistent_thread()
    {
        var native = new FakeNative();
        var service = new DisplayPowerService(native.Call);

        service.SetKeepAwake(true);
        WaitFor(() => service.IsKeepingAwake);
        service.SetKeepAwake(false);
        WaitFor(() => !service.IsKeepingAwake);
        service.SetKeepAwake(true);
        service.Dispose();

        Assert.Equal(DisplayPowerService.KeepAwakeFlags, native.Calls[0].Flags);
        Assert.Equal(DisplayPowerService.ReleaseFlags, native.Calls[1].Flags);
        Assert.All(native.Calls, c => Assert.Equal(service.ThreadId, c.ThreadId));
        Assert.NotEqual(Environment.CurrentManagedThreadId, service.ThreadId);
    }

    [Fact]
    public void Repeated_requests_are_sent_once()
    {
        var native = new FakeNative();
        using (var service = new DisplayPowerService(native.Call))
        {
            for (var i = 0; i < 10; i++)
                service.SetKeepAwake(true);
            WaitFor(() => service.IsKeepingAwake);
        }

        Assert.Equal(2, native.Calls.Count); // one request, one release at exit
    }

    [Fact]
    public void Exit_releases_the_request()
    {
        var native = new FakeNative();
        var service = new DisplayPowerService(native.Call);
        service.SetKeepAwake(true);
        service.Dispose();

        Assert.Equal(DisplayPowerService.ReleaseFlags, native.Calls[^1].Flags);
        Assert.False(service.IsKeepingAwake);
    }

    [Fact]
    public void Api_failure_is_not_recorded_as_success()
    {
        var native = new FakeNative { Result = 0 };
        using var service = new DisplayPowerService(native.Call);
        service.SetKeepAwake(true);
        WaitFor(() => native.Calls.Count == 1);
        Assert.False(service.IsKeepingAwake);
    }

    [Fact]
    public void Failed_request_is_sent_again_on_the_next_call()
    {
        // Review finding: one failure used to make every later SetKeepAwake(true) a skipped repeat.
        var native = new FakeNative { Result = 0 };
        using var service = new DisplayPowerService(native.Call);
        service.SetKeepAwake(true);
        WaitFor(() => native.Calls.Count == 1);
        Thread.Sleep(50); // let the power thread record the failure

        native.Result = 1;
        service.SetKeepAwake(true);
        WaitFor(() => service.IsKeepingAwake);
        Assert.Equal(2, native.Calls.Count);
    }

    [Fact]
    public void Nothing_is_sent_when_never_requested()
    {
        var native = new FakeNative();
        new DisplayPowerService(native.Call).Dispose();
        Assert.Empty(native.Calls);
    }
}

public class PlaybackSessionGateTests
{
    [Fact]
    public void Event_raised_while_the_old_media_stops_is_ignored()
    {
        var gate = new PlaybackSessionGate();
        var video1 = gate.Begin();

        // Operator selects video 2: the session ends before VLC is told to stop video 1.
        gate.End();
        var raisedDuringStop = gate.Current; // what an EndReached raised by the stop captures
        var video2 = gate.Begin();

        Assert.Null(raisedDuringStop);
        Assert.False(gate.IsCurrent(video1));
        Assert.True(gate.IsCurrent(video2));
    }

    [Fact]
    public void Old_event_handled_late_does_not_match_new_media()
    {
        // The failure the plan describes: an old event captured before the switch but handled on the UI
        // thread afterwards. A version read at handling time would match; the captured session does not.
        var gate = new PlaybackSessionGate();
        var captured = gate.Begin();      // EndReached raised for video 1 ...
        gate.End();
        gate.Begin();                     // ... video 2 starts before the UI thread handles it
        Assert.False(gate.IsCurrent(captured));
    }

    [Fact]
    public void Switching_to_an_image_leaves_no_session_for_video_events()
    {
        var gate = new PlaybackSessionGate();
        var video = gate.Begin();
        gate.End(); // ShowImage ends the session before stopping VLC
        Assert.False(gate.IsCurrent(video));
        Assert.Null(gate.Current);
    }

    [Fact]
    public void Rapid_switching_only_ever_honours_the_latest_session()
    {
        var gate = new PlaybackSessionGate();
        var sessions = new List<PlaybackSessionGate.Session>();
        for (var i = 0; i < 25; i++)
        {
            gate.End();
            sessions.Add(gate.Begin());
        }

        Assert.Single(sessions, s => gate.IsCurrent(s));
        Assert.True(gate.IsCurrent(sessions[^1]));
        Assert.False(gate.IsCurrent(null));
    }
}
