namespace ChurchDisplayApp.Services;

/// <summary>
/// Decides how often the live preview asks VLC for a video frame. After several seconds of nothing
/// but failures it slows down, so a video VLC cannot snapshot is not asked five times a second for its whole length.
/// </summary>
public sealed class PreviewBackoff
{
    public const int FailuresBeforeSlowing = 5;
    /// <summary>A video normally gives no frame for its first second or so; do not slow down for that.</summary>
    public static readonly TimeSpan FailingFor = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SlowInterval = TimeSpan.FromSeconds(5);

    private int _failures;
    private DateTime _firstFailureUtc = DateTime.MinValue;
    private DateTime _lastAttemptUtc = DateTime.MinValue;

    public bool IsSlowed => _failures >= FailuresBeforeSlowing && _lastAttemptUtc - _firstFailureUtc >= FailingFor;

    public bool ShouldAttempt(DateTime nowUtc) => !IsSlowed || nowUtc - _lastAttemptUtc >= SlowInterval;

    public void RecordSuccess() => _failures = 0;

    public void RecordFailure(DateTime nowUtc)
    {
        if (_failures == 0)
            _firstFailureUtc = nowUtc;
        _lastAttemptUtc = nowUtc;
        if (_failures < FailuresBeforeSlowing)
            _failures++;
    }

    /// <summary>Call when the media changes: the new video may work.</summary>
    public void Reset() => _failures = 0;
}
