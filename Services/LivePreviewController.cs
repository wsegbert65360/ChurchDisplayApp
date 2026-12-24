using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ChurchDisplayApp.Models;
using Serilog;

namespace ChurchDisplayApp.Services;

/// <summary>
/// Keeps the operator's preview image in step with the projector output. The refresh rate adapts to what is
/// showing: a few frames a second for video, slow for still images, and very slow when idle.
/// The label says whether the congregation is actually seeing it (from the shared <see cref="ProjectorDisplayState"/>),
/// a blanked output previews as black, and a frame from earlier media is never left on screen.
/// </summary>
public sealed class LivePreviewController
{
    private enum PreviewKind { None, Image, Video }

    /// <summary>How long a playing video may go without a fresh frame before the preview says so.</summary>
    private static readonly TimeSpan StaleFrameAfter = TimeSpan.FromSeconds(2);

    private static readonly BitmapSource BlackFrame = CreateBlackFrame();

    private readonly Func<LiveOutputWindow?> _getLiveWindow;
    private readonly Image _previewImage;
    private readonly TextBlock _previewLabel;
    private readonly ProjectorDisplayState? _displayState;
    private readonly DispatcherTimer _timer;
    private PreviewKind? _lastKind;
    private string? _lastPath;
    private long? _lastSession;
    private ProjectorStatus _lastStatus = ProjectorStatus.Connected;
    private DateTime _lastFrameUtc = DateTime.MinValue;
    private readonly PreviewBackoff _videoBackoff = new();
    private bool _updateInProgress;
    // Set when a change arrived (or a result was discarded) while an update was running; triggers one more pass.
    private bool _refreshPending;

    /// <summary>How many snapshot results were thrown away because the output changed while they were taken.</summary>
    public long DiscardedSnapshots { get; private set; }

    public LivePreviewController(Func<LiveOutputWindow?> getLiveWindow, Image previewImage, TextBlock previewLabel,
        ProjectorDisplayState? displayState = null)
    {
        _getLiveWindow = getLiveWindow ?? throw new ArgumentNullException(nameof(getLiveWindow));
        _previewImage = previewImage ?? throw new ArgumentNullException(nameof(previewImage));
        _previewLabel = previewLabel ?? throw new ArgumentNullException(nameof(previewLabel));
        _displayState = displayState;

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(AppConstants.UI.LivePreviewIdleIntervalMs)
        };
        _timer.Tick += Timer_Tick;

        // Blank, hide or disconnect should show in the preview at once, not at the next slow idle tick.
        if (_displayState != null)
            _displayState.Changed += (s, e) => Timer_Tick(this, EventArgs.Empty);
    }

    /// <summary>Gets how many refreshes were skipped because the previous one was still running.</summary>
    public long DroppedFrames { get; private set; }

    public void Start() => _timer.Start();

    public void Stop()
    {
        _timer.Stop();
        if (DroppedFrames > 0)
            Log.Information("Live preview dropped {Count} frames during this session", DroppedFrames);
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        // Drop this tick if the previous snapshot is still in flight, but remember to look again as soon as it
        // finishes: a blank or disconnect reported now must not wait for the next (possibly slow) tick.
        if (_updateInProgress)
        {
            DroppedFrames++;
            _refreshPending = true;
            return;
        }

        _updateInProgress = true;
        _refreshPending = false;
        try
        {
            await UpdateAsync();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Live preview update failed");
        }
        finally
        {
            _updateInProgress = false;
        }

        if (_refreshPending)
        {
            _refreshPending = false;
            _ = _previewImage.Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => Timer_Tick(this, EventArgs.Empty)));
        }
    }

    private async Task UpdateAsync()
    {
        var liveWindow = _getLiveWindow();
        if (liveWindow == null || liveWindow.IsDisposed)
        {
            _previewImage.Source = null;
            _previewLabel.Text = "Live Output (Loading...)";
            return;
        }

        var status = _displayState?.Status ?? ProjectorStatus.Connected;
        var statusLabel = ProjectorDisplayState.PreviewLabel(status);
        var currentPath = liveWindow.CurrentMediaPath;
        var kind = currentPath == null ? PreviewKind.None
            : MediaConstants.IsImage(currentPath) ? PreviewKind.Image
            : MediaConstants.IsVideo(currentPath) ? PreviewKind.Video
            : PreviewKind.None;

        if (kind != _lastKind)
        {
            _lastKind = kind;
            _timer.Interval = TimeSpan.FromMilliseconds(kind switch
            {
                PreviewKind.Video => AppConstants.UI.LivePreviewIntervalMs,
                PreviewKind.Image => AppConstants.UI.LivePreviewImageIntervalMs,
                _ => AppConstants.UI.LivePreviewIdleIntervalMs
            });
        }

        // New media, the same video started again, or the output just stopped reaching the congregation: drop
        // the old frame straight away so it cannot be mistaken for what is on screen now.
        var session = liveWindow.PlaybackSessionId;
        if (PreviewFrameReset.Needed(_lastPath, _lastSession, _lastStatus, currentPath, session, status))
        {
            _previewImage.Source = BlackFrame;
            _lastFrameUtc = DateTime.MinValue;
            _videoBackoff.Reset();
        }
        _lastPath = currentPath;
        if (session != null) _lastSession = session; // pause/blank keep the session; null means stopped/image
        _lastStatus = status;

        if (currentPath == null)
        {
            _previewImage.Source = BlackFrame;
            _previewLabel.Text = status is ProjectorStatus.Connected or ProjectorStatus.Blanked
                ? "Projector Black · No Media"
                : $"{statusLabel} · No Media";
            return;
        }

        // Blanked: the congregation sees black, so the preview shows black too.
        if (!liveWindow.IsShowingContent)
        {
            _previewImage.Source = BlackFrame;
            _previewLabel.Text = status == ProjectorStatus.Connected
                ? ProjectorDisplayState.PreviewLabel(ProjectorStatus.Blanked)
                : $"{statusLabel} · Black";
            return;
        }

        // Audio (or anything that is neither image nor video): the projector shows no picture, so neither does
        // the preview. Never ask VLC for a frame here: a leftover frame from earlier video must not reappear.
        if (kind == PreviewKind.None)
        {
            _previewImage.Source = BlackFrame;
            _previewLabel.Text = $"{statusLabel} · Audio";
            return;
        }

        // Paused video: VLC returns no snapshot, so keep the last real frame (it is the paused frame).
        if (kind == PreviewKind.Video && !liveWindow.IsPlaying && !ReferenceEquals(_previewImage.Source, BlackFrame)
            && _previewImage.Source != null)
        {
            _previewLabel.Text = $"{statusLabel} · Paused";
            return;
        }

        // VLC keeps failing to give a frame of this video: ask only now and then.
        if (kind == PreviewKind.Video && liveWindow.IsPlaying && !_videoBackoff.ShouldAttempt(DateTime.UtcNow))
        {
            _previewLabel.Text = $"{statusLabel} · Waiting for video…";
            return;
        }

        // Capture what this snapshot is for, so the result can be checked after the await.
        var requested = Capture(liveWindow, status);

        // For images this is just the displayed bitmap (no disk I/O); for video it is a VLC snapshot.
        var snapshot = await liveWindow.GetCurrentSnapshotAsync();

        // Anything may have changed while the snapshot was taken: a blank, a disconnect, new media, a new
        // window. If so, publish nothing from this pass (not the frame, not the label) and look again at once.
        var now = _getLiveWindow();
        if (now == null || now.IsDisposed
            || !PreviewSnapshotKey.StillCurrent(requested, Capture(now, _displayState?.Status ?? ProjectorStatus.Connected)))
        {
            DiscardedSnapshots++;
            _refreshPending = true;
            return;
        }

        if (snapshot != null)
        {
            if (!ReferenceEquals(snapshot, _previewImage.Source))
                _previewImage.Source = snapshot;
            _lastFrameUtc = DateTime.UtcNow;
            _videoBackoff.RecordSuccess();
            _previewLabel.Text = statusLabel;
            return;
        }

        if (kind == PreviewKind.Video && liveWindow.IsPlaying)
        {
            _videoBackoff.RecordFailure(DateTime.UtcNow);

            // No fresh frame: say so rather than let an old frame pass for the current one.
            var stale = _lastFrameUtc == DateTime.MinValue || DateTime.UtcNow - _lastFrameUtc > StaleFrameAfter;
            _previewLabel.Text = stale ? $"{statusLabel} · Waiting for video…" : statusLabel;
        }
        else if (kind == PreviewKind.Video)
        {
            // Paused before any frame arrived: the preview stays black; the label must not claim live video.
            _previewLabel.Text = $"{statusLabel} · Paused";
        }
    }

    private static PreviewSnapshotKey Capture(LiveOutputWindow window, ProjectorStatus status) =>
        new(window, status, window.CurrentMediaPath, window.ContentVersion, window.PlaybackSessionId,
            window.IsShowingContent);

    private static BitmapSource CreateBlackFrame()
    {
        const int width = 16, height = 9;
        var pixels = new byte[width * height * 3]; // Bgr24 zeros = opaque black
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        bmp.Freeze();
        return bmp;
    }
}
