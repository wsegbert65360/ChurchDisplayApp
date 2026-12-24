using ChurchDisplayApp.Services;
using Xunit;

namespace ChurchDisplayApp.Tests;

public class PreviewBackoffTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 17, 0, 0, DateTimeKind.Utc);

    private static PreviewBackoff Slowed()
    {
        var backoff = new PreviewBackoff();
        for (var i = PreviewBackoff.FailuresBeforeSlowing - 1; i >= 0; i--)
            backoff.RecordFailure(Now - i * PreviewBackoff.FailingFor); // the last one is at Now
        return backoff;
    }

    [Fact]
    public void AFewFailuresDoNotSlowThePreview()
    {
        var backoff = new PreviewBackoff();
        for (var i = 0; i < PreviewBackoff.FailuresBeforeSlowing - 1; i++)
            backoff.RecordFailure(Now);
        Assert.True(backoff.ShouldAttempt(Now));
    }

    [Fact]
    public void AVideoThatIsSlowToStartKeepsFullSpeed()
    {
        // Five tries a second for two seconds, before VLC has its first frame.
        var backoff = new PreviewBackoff();
        for (var i = 0; i < 10; i++)
            backoff.RecordFailure(Now.AddMilliseconds(200 * i));
        Assert.True(backoff.ShouldAttempt(Now.AddSeconds(2)));
    }

    [Fact]
    public void RepeatedFailuresWaitForTheSlowInterval()
    {
        var backoff = Slowed();
        Assert.False(backoff.ShouldAttempt(Now.AddSeconds(1)));
        Assert.True(backoff.ShouldAttempt(Now + PreviewBackoff.SlowInterval));
    }

    [Fact]
    public void AGoodFrameOrNewMediaRestoresFullSpeed()
    {
        var afterFrame = Slowed();
        afterFrame.RecordSuccess();
        Assert.True(afterFrame.ShouldAttempt(Now));

        var afterNewMedia = Slowed();
        afterNewMedia.Reset();
        Assert.True(afterNewMedia.ShouldAttempt(Now));
    }
}
