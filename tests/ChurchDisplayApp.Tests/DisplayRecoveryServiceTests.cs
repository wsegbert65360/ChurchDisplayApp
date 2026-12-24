using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

public class DisplayRecoveryServiceTests
{
    private sealed class FakeHost : IDisplayRecoveryHost
    {
        private readonly Queue<DisplayRecoveryOutcome> _outcomes;
        private readonly DisplayRecoveryOutcome _default;
        private int _running;

        public FakeHost(DisplayRecoveryOutcome @default, params DisplayRecoveryOutcome[] outcomes)
        {
            _default = @default;
            _outcomes = new Queue<DisplayRecoveryOutcome>(outcomes);
        }

        public int ProtectCalls;
        public int RecoverCalls;
        public int MaxConcurrent;
        public TimeSpan RecoverDuration = TimeSpan.Zero;

        public void ProtectOperatorScreen() => Interlocked.Increment(ref ProtectCalls);

        public async Task<DisplayRecoveryOutcome> RecoverAsync(CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _running);
            MaxConcurrent = Math.Max(MaxConcurrent, now);
            Interlocked.Increment(ref RecoverCalls);
            try
            {
                if (RecoverDuration > TimeSpan.Zero)
                    await Task.Delay(RecoverDuration);
                lock (_outcomes)
                    return _outcomes.Count > 0 ? _outcomes.Dequeue() : _default;
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(20);

    private static DisplayRecoveryService Create(FakeHost host, TimeSpan? debounce = null) =>
        new(host, work => work(), debounce ?? TimeSpan.FromMilliseconds(80), new[] { Short, Short, Short },
            subscribeToSystemEvents: false);

    [Fact]
    public async Task Burst_of_notifications_causes_one_recovery_after_they_stop()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.Restored);
        using var service = Create(host);

        for (var i = 0; i < 6; i++)
        {
            service.NotifyDisplayChanged("hdmi");
            await Task.Delay(10);
        }
        await service.LastRun;

        Assert.Equal(1, host.RecoverCalls);
        // The operator was protected straight away for every notification, before the debounce.
        Assert.Equal(6, host.ProtectCalls);
    }

    [Fact]
    public async Task Projector_that_appears_late_is_picked_up_by_a_retry()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.Restored,
            DisplayRecoveryOutcome.ProjectorMissing, DisplayRecoveryOutcome.ProjectorMissing);
        using var service = Create(host);

        service.NotifyDisplayChanged("projector powered on");
        await service.LastRun;

        Assert.Equal(3, host.RecoverCalls);
    }

    [Fact]
    public async Task Gives_up_after_the_retries_and_waits_for_the_next_event()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.Failed);
        using var service = Create(host);

        service.NotifyDisplayChanged("unplugged");
        await service.LastRun;
        Assert.Equal(4, host.RecoverCalls); // first try + 3 retries

        service.NotifyDisplayChanged("plugged back in");
        await service.LastRun;
        Assert.Equal(8, host.RecoverCalls);
    }

    [Fact]
    public async Task Keeps_checking_while_windows_reports_no_display_ids()
    {
        // Review finding: a brief loss of display IDs must not make recovery give up after the normal retries.
        var host = new FakeHost(DisplayRecoveryOutcome.Restored,
            Enumerable.Repeat(DisplayRecoveryOutcome.IdentitiesUnavailable, 6).ToArray());
        using var service = new DisplayRecoveryService(host, work => work(), TimeSpan.FromMilliseconds(10),
            new[] { Short, Short, Short }, subscribeToSystemEvents: false, identityRetries: 5);

        service.NotifyDisplayChanged("hdmi");
        await service.LastRun;

        Assert.Equal(7, host.RecoverCalls); // 6 without IDs, then restored
    }

    [Fact]
    public async Task Manual_reset_does_not_wait_for_the_identity_retries()
    {
        // The RESET PROJECTOR button is locked until this returns; the long checks continue in the background.
        var host = new FakeHost(DisplayRecoveryOutcome.IdentitiesUnavailable);
        using var service = new DisplayRecoveryService(host, work => work(), TimeSpan.FromMilliseconds(10),
            new[] { Short, Short, Short }, subscribeToSystemEvents: false, identityRetries: 100000);

        await service.RecoverNowAsync("reset").WaitAsync(TimeSpan.FromSeconds(10));
        var background = service.LastRun;
        Assert.False(background.IsCompleted);

        service.CancelPending();
        await background.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Identity_retries_are_bounded()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.IdentitiesUnavailable);
        using var service = new DisplayRecoveryService(host, work => work(), TimeSpan.FromMilliseconds(10),
            new[] { Short, Short, Short }, subscribeToSystemEvents: false, identityRetries: 2);

        service.NotifyDisplayChanged("hdmi");
        await service.LastRun;

        Assert.Equal(6, host.RecoverCalls); // first try + 3 retries + 2 identity retries
    }

    [Theory]
    [InlineData(DisplayRecoveryOutcome.HiddenByOperator)]
    [InlineData(DisplayRecoveryOutcome.NeedsOperatorChoice)]
    [InlineData(DisplayRecoveryOutcome.Restored)]
    public async Task Does_not_retry_when_there_is_nothing_to_fix(DisplayRecoveryOutcome outcome)
    {
        var host = new FakeHost(outcome);
        using var service = Create(host);

        service.NotifyDisplayChanged("change");
        await service.LastRun;

        Assert.Equal(1, host.RecoverCalls);
    }

    [Fact]
    public async Task New_event_cancels_outdated_retries()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.Failed);
        var service = new DisplayRecoveryService(host, work => work(), TimeSpan.FromMilliseconds(10),
            new[] { TimeSpan.FromSeconds(30) }, subscribeToSystemEvents: false);

        service.NotifyDisplayChanged("first");
        var first = service.LastRun;
        await Task.Delay(150); // first attempt done, now waiting 30 s to retry
        Assert.Equal(1, host.RecoverCalls);

        service.NotifyDisplayChanged("second");
        await first; // the 30 s wait was cancelled, so this ends promptly
        Assert.True(first.IsCompleted);

        service.Dispose();
    }

    [Fact]
    public async Task Recoveries_never_overlap()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.Restored) { RecoverDuration = TimeSpan.FromMilliseconds(60) };
        using var service = Create(host, TimeSpan.Zero);

        var a = service.RecoverNowAsync("reset 1");
        var b = service.RecoverNowAsync("reset 2");
        var c = service.RecoverNowAsync("reset 3");
        await Task.WhenAll(a, b, c);

        Assert.Equal(1, host.MaxConcurrent);
    }

    [Fact]
    public async Task Dispose_cancels_pending_recovery()
    {
        var host = new FakeHost(DisplayRecoveryOutcome.Restored);
        var service = Create(host, TimeSpan.FromMilliseconds(200));

        service.NotifyDisplayChanged("change during shutdown");
        var run = service.LastRun;
        service.Dispose();
        await run;

        Assert.Equal(0, host.RecoverCalls);

        // Events after shutdown are ignored.
        service.NotifyDisplayChanged("late");
        Assert.Equal(0, host.RecoverCalls);
    }
}
