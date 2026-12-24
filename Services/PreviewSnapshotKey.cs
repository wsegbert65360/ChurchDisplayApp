namespace ChurchDisplayApp.Services;

/// <summary>
/// What a preview snapshot was taken for: the output window, projector status, media, content version and
/// playback session. A snapshot is published only if the key is unchanged once the (asynchronous) capture
/// finishes, so a frame from earlier media, a blanked output or a replaced window never reaches the preview.
/// </summary>
public readonly record struct PreviewSnapshotKey(
    object Window,
    ProjectorStatus Status,
    string? MediaPath,
    int ContentVersion,
    long? PlaybackSessionId,
    bool ShowingContent)
{
    /// <summary>True when <paramref name="now"/> still describes what <paramref name="requested"/> was taken for.</summary>
    public static bool StillCurrent(PreviewSnapshotKey requested, PreviewSnapshotKey now) =>
        ReferenceEquals(requested.Window, now.Window)
        && requested.Status == now.Status
        && string.Equals(requested.MediaPath, now.MediaPath, StringComparison.OrdinalIgnoreCase)
        && requested.ContentVersion == now.ContentVersion
        && requested.PlaybackSessionId == now.PlaybackSessionId
        && now.ShowingContent;
}

/// <summary>When the preview must drop the frame it is showing (go black) before showing anything else.</summary>
public static class PreviewFrameReset
{
    /// <summary>
    /// True when the frame on screen may no longer match the output: different media, the same video started
    /// again (new playback session, so the old frame is from the previous run), or the congregation stopped
    /// seeing the output (hidden, disconnected, error), where a leftover frame would look live.
    /// Pause and resume keep the same session, so the paused frame is kept.
    /// </summary>
    public static bool Needed(string? lastPath, long? lastSession, ProjectorStatus lastStatus,
        string? path, long? session, ProjectorStatus status)
    {
        if (!string.Equals(lastPath, path, StringComparison.OrdinalIgnoreCase))
            return true;
        if (session != null && session != lastSession)
            return true;
        return status != lastStatus && !IsSeenByCongregation(status) && IsSeenByCongregation(lastStatus);
    }

    private static bool IsSeenByCongregation(ProjectorStatus status) =>
        status is ProjectorStatus.Connected or ProjectorStatus.Blanked or ProjectorStatus.TestWindow;
}
