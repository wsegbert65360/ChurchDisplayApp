namespace ChurchDisplayApp.Models;

/// <summary>
/// Status information sent to remote control clients.
/// </summary>
/// <param name="PlaylistVersion">Changes whenever the playlist is edited, so the remote knows to reload it.</param>
public record RemoteStatus(
    string Title,
    double ProgressPercent,
    string CurrentTime,
    string Duration,
    double Volume,
    int PlayingIndex = -1,
    bool IsPlaying = false,
    bool IsBlanked = false,
    int PlaylistVersion = 0
);

/// <summary>
/// Playlist item information sent to remote control clients.
/// </summary>
public record RemotePlaylistItem(
    int Index,
    string FileName
);

/// <summary>
/// The playlist as the remote sees it. <see cref="Version"/> is sent back with play requests so a tap on
/// a stale list (the operator reordered or deleted items since it loaded) is rejected instead of playing
/// whatever now sits at that position.
/// </summary>
public record RemotePlaylist(
    int Version,
    IReadOnlyList<RemotePlaylistItem> Items
);

/// <summary>Result of a remote request to play a playlist item.</summary>
public enum RemotePlayResult
{
    /// <summary>Playback was started.</summary>
    Started,

    /// <summary>The remote's playlist is out of date; it should reload and let the user tap again.</summary>
    StalePlaylist,

    /// <summary>The index is outside the playlist.</summary>
    NotFound,

    /// <summary>The media engine is not ready yet.</summary>
    NotReady,

    /// <summary>The item's file is missing or its drive is disconnected. Playback was not changed.</summary>
    FileMissing,

    /// <summary>The request was accepted but playback did not start (damaged file, nothing to play...).</summary>
    Failed
}

/// <summary>A play result plus an operator-facing explanation for the phone when it did not start.</summary>
public sealed record RemotePlayOutcome(RemotePlayResult Result, string? Message = null)
{
    public static RemotePlayOutcome Started { get; } = new(RemotePlayResult.Started);
}

/// <summary>How a play outcome is sent back to the phone.</summary>
public static class RemoteResponses
{
    /// <summary>HTTP status code and JSON body for a play outcome. Every failure carries a reason and a message.</summary>
    public static (int StatusCode, object Body) ForPlay(RemotePlayOutcome outcome) => outcome.Result switch
    {
        RemotePlayResult.Started => (200, new { ok = true }),
        RemotePlayResult.StalePlaylist => (409, new { ok = false, reason = "playlist-changed",
            message = outcome.Message ?? "The playlist changed on the computer. Tap the item again." }),
        RemotePlayResult.NotFound => (404, new { ok = false, reason = "not-found",
            message = outcome.Message ?? "That item is no longer in the playlist." }),
        RemotePlayResult.FileMissing => (422, new { ok = false, reason = "file-missing",
            message = outcome.Message ?? "The file is missing or its drive is disconnected." }),
        RemotePlayResult.Failed => (422, new { ok = false, reason = "failed",
            message = outcome.Message ?? "Playback did not start." }),
        _ => (503, new { ok = false, reason = "not-ready",
            message = outcome.Message ?? "The app is starting or closing." })
    };
}
