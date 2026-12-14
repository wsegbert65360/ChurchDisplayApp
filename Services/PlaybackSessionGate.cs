namespace ChurchDisplayApp.Services;

/// <summary>
/// Ties VLC callbacks to the playback that produced them. A callback captures <see cref="Current"/> on the VLC
/// thread at the moment the event is raised, and acts later only if that same session is still current.
/// The session is ended before VLC is told to stop, so events raised while the old media is stopping carry no
/// session (or an old one) and are ignored - reading a version number when the event is finally handled
/// on the UI thread would wrongly match the new media.
/// </summary>
public sealed class PlaybackSessionGate
{
    public sealed class Session
    {
        internal Session(long id) => Id = id;
        public long Id { get; }
        public override string ToString() => $"session {Id}";
    }

    private Session? _current;
    private long _nextId;

    /// <summary>The session events should be attributed to right now, or null while stopping or idle.</summary>
    public Session? Current => Volatile.Read(ref _current);

    /// <summary>Starts a new session. Call after the previous media has fully stopped and before starting the new one.</summary>
    public Session Begin()
    {
        var session = new Session(Interlocked.Increment(ref _nextId));
        Volatile.Write(ref _current, session);
        return session;
    }

    /// <summary>Ends the current session. Call before stopping VLC or switching away from video.</summary>
    public void End() => Volatile.Write(ref _current, null);

    /// <summary>True when <paramref name="session"/> is still the current one.</summary>
    public bool IsCurrent(Session? session) => session != null && ReferenceEquals(session, Current);
}
