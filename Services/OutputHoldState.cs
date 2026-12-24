namespace ChurchDisplayApp.Services;

/// <summary>
/// Remembers what the operator asked the live output to do with sound and motion, independently of what VLC
/// has managed to do so far. VLC cannot pause media that is still opening or buffering, and it may reset the
/// volume when playback starts, so the live window re-applies this state whenever VLC reports that playback
/// has (re)started. Blank silences output without forgetting the intended volume.
/// </summary>
public sealed class OutputHoldState
{
    private readonly object _lock = new();
    private bool _blanked;
    private bool _pauseRequested;
    private int _targetVolume = 100;

    /// <summary>True from Blank until the next intentional playback (play, resume, new media or stop).</summary>
    public bool IsBlanked { get { lock (_lock) return _blanked; } }

    /// <summary>True from Pause until the next intentional playback (play, resume, new media or stop).</summary>
    public bool IsPauseRequested { get { lock (_lock) return _pauseRequested; } }

    /// <summary>The volume (0-100) the operator chose. Kept while blanked so it can be restored.</summary>
    public int TargetVolume { get { lock (_lock) return _targetVolume; } }

    /// <summary>The volume (0-100) VLC should use right now: silent while blanked.</summary>
    public int EffectiveVolume { get { lock (_lock) return _blanked ? 0 : _targetVolume; } }

    /// <summary>True while playback that VLC starts by itself (for example after buffering) must be paused again.</summary>
    public bool ShouldHoldPaused { get { lock (_lock) return _blanked || _pauseRequested; } }

    public void SetTargetVolume(int volume)
    {
        lock (_lock) _targetVolume = Math.Clamp(volume, 0, 100);
    }

    /// <summary>Picture and sound must stay off until intentional playback.</summary>
    public void Blank()
    {
        lock (_lock) _blanked = true;
    }

    /// <summary>Playback must stay paused until intentional playback. Repeating it changes nothing.</summary>
    public void RequestPause()
    {
        lock (_lock) _pauseRequested = true;
    }

    /// <summary>Intentional playback or stop: lifts blank and pause, keeping the intended volume.</summary>
    public void Release()
    {
        lock (_lock)
        {
            _blanked = false;
            _pauseRequested = false;
        }
    }
}
