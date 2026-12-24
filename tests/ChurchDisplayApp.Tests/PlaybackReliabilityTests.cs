using System.IO;
using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

/// <summary>Phase 1 task 2 (Blank) and task 4 (Pause): the intent the live window re-applies to VLC.</summary>
public class OutputHoldStateTests
{
    [Fact]
    public void Blank_silences_but_remembers_the_intended_volume()
    {
        var hold = new OutputHoldState();
        hold.SetTargetVolume(80);

        hold.Blank();

        Assert.Equal(0, hold.EffectiveVolume);
        Assert.Equal(80, hold.TargetVolume);
    }

    [Fact]
    public void Media_that_starts_after_Blank_during_buffering_is_held_paused_and_silent()
    {
        // Blank pressed immediately after Play, before VLC could pause anything.
        var hold = new OutputHoldState();
        hold.SetTargetVolume(70);
        hold.Blank();

        // VLC reports Playing later: the window re-applies this state.
        Assert.True(hold.ShouldHoldPaused);
        Assert.Equal(0, hold.EffectiveVolume);
    }

    [Fact]
    public void Volume_changed_while_blanked_stays_silent_until_playback_then_uses_the_new_value()
    {
        var hold = new OutputHoldState();
        hold.SetTargetVolume(50);
        hold.Blank();
        hold.SetTargetVolume(90); // operator moves the slider during the blank

        Assert.Equal(0, hold.EffectiveVolume);
        hold.Release();           // Play
        Assert.Equal(90, hold.EffectiveVolume);
        Assert.False(hold.ShouldHoldPaused);
    }

    [Fact]
    public void Repeated_pause_never_resumes()
    {
        var hold = new OutputHoldState();
        for (var i = 0; i < 5; i++)
        {
            hold.RequestPause();
            Assert.True(hold.ShouldHoldPaused);
        }

        hold.Release(); // only Play resumes
        Assert.False(hold.ShouldHoldPaused);
    }

    [Fact]
    public void Pause_does_not_silence_and_blank_after_pause_keeps_it_paused()
    {
        var hold = new OutputHoldState();
        hold.SetTargetVolume(60);
        hold.RequestPause();
        Assert.Equal(60, hold.EffectiveVolume);

        hold.Blank();
        Assert.True(hold.ShouldHoldPaused);
        Assert.Equal(0, hold.EffectiveVolume);

        hold.Release();
        Assert.False(hold.IsBlanked);
        Assert.False(hold.IsPauseRequested);
        Assert.Equal(60, hold.EffectiveVolume);
    }

    [Fact]
    public void Target_volume_is_clamped()
    {
        var hold = new OutputHoldState();
        hold.SetTargetVolume(250);
        Assert.Equal(100, hold.TargetVolume);
        hold.SetTargetVolume(-5);
        Assert.Equal(0, hold.TargetVolume);
    }
}

/// <summary>Phase 1 task 5: Amen requests are superseded and cancelled consistently.</summary>
public class SupersedingRequestGateTests
{
    [Fact]
    public void A_new_request_cancels_the_previous_one()
    {
        var gate = new SupersedingRequestGate();
        var first = gate.Begin();
        var second = gate.Begin();

        Assert.True(first.IsCancellationRequested);
        Assert.False(second.IsCancellationRequested);
    }

    [Fact]
    public void CancelAll_cancels_the_pending_request_and_is_safe_when_idle()
    {
        var gate = new SupersedingRequestGate();
        gate.CancelAll(); // nothing pending

        var request = gate.Begin();
        gate.CancelAll();
        Assert.True(request.IsCancellationRequested);

        gate.CancelAll(); // again
        Assert.False(gate.Begin().IsCancellationRequested);
    }

    [Fact]
    public async Task Stop_during_the_pending_delay_prevents_the_Amen()
    {
        var gate = new SupersedingRequestGate();
        var request = gate.Begin();
        var delay = Task.Delay(TimeSpan.FromSeconds(5), request);

        gate.CancelAll(); // operator pressed Stop within 150 ms
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delay);
    }

    [Fact]
    public void Tokens_remain_usable_after_being_superseded()
    {
        var gate = new SupersedingRequestGate();
        var old = gate.Begin();
        gate.Begin();

        // Registering on a superseded token must not throw (the source is not disposed).
        var ran = false;
        using (old.Register(() => ran = true)) { }
        Assert.True(ran);
    }
}

public class AmenResolveServiceTests
{
    private static string MissingSoundFont() =>
        Path.Combine(Path.GetTempPath(), $"cda-test-missing-{Guid.NewGuid():N}.sf2");

    [Fact]
    public async Task A_cancelled_request_returns_without_playing()
    {
        using var service = new AmenResolveService(MissingSoundFont());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var run = service.ExecuteResolveAsync(1.0f, cts.Token);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2))));
    }

    [Fact]
    public async Task Repeated_requests_do_not_hang_or_throw()
    {
        using var service = new AmenResolveService(MissingSoundFont());
        var runs = Enumerable.Range(0, 5).Select(_ => service.ExecuteResolveAsync(0.5f)).ToArray();
        var all = Task.WhenAll(runs);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10))));
        service.Cancel(); // safe with nothing playing
    }

    [Fact]
    public async Task Requests_after_dispose_are_ignored()
    {
        var service = new AmenResolveService(MissingSoundFont());
        service.Dispose();
        await service.ExecuteResolveAsync(1.0f); // must not throw
        service.Cancel();
    }
}
