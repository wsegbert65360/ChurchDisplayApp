using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using ChurchDisplayApp.Models;

namespace ChurchDisplayApp;



/// <summary>
/// The primary display window that projects media (video, images, text) to the target monitor.
/// Uses LibVLC for high-performance media playback.
/// </summary>
public class LiveOutputWindow : Window, IDisposable
{
    private readonly TextBlock _filenameLabel;
    private readonly VideoView _videoView;
    private readonly LibVLC _libVLC;
    private readonly LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private readonly Image _imageDisplay;
    private readonly ProgressBar _progressBar;
    private readonly Grid _contentGrid;
    private readonly DispatcherTimer _timer;
    private bool _isPlaying = false;
    private string? _currentMediaPath;
    // Intended volume plus blank/pause requests, re-applied whenever VLC (re)starts playback.
    private readonly Services.OutputHoldState _hold = new();
    private Media? _currentMedia; // Track current media for proper disposal
    private readonly string[] _snapshotTempPaths;
    private int _snapshotSlot;
    private readonly object _playerLock = new();
    private int _mediaVersion;
    // Which video playback VLC events belong to. See PlaybackSessionGate for why a version check is not enough.
    private readonly Services.PlaybackSessionGate _vlcSessions = new();
    public bool IsDisposed { get; private set; }

    /// <summary>False when the VLC media player could not be created; audio and video cannot play.</summary>
    public bool IsPlayerAvailable => _mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero;

    /// <summary>Why the VLC media player could not be created, or null when it was.</summary>
    public string? PlayerInitError { get; }

    /// <summary>True while the output is blanked (picture hidden and sound silenced).</summary>
    public bool IsBlanked => _hold.IsBlanked;

    /// <summary>
    /// True when an image or video is visible in the output; false when it is black (blanked, stopped, or still
    /// loading). Independent of whether the window itself is shown.
    /// </summary>
    public bool IsShowingContent =>
        (_imageDisplay.Visibility == Visibility.Visible && _imageDisplay.Source != null)
        || _videoView.Visibility == Visibility.Visible;

    /// <summary>
    /// Changes whenever the output's content changes (new media, stop, blank). Lets a caller that awaited
    /// something tell whether what it captured is still current. Read on the UI thread.
    /// </summary>
    public int ContentVersion => _mediaVersion;

    /// <summary>Id of the current VLC playback session, or null when no video session is active.</summary>
    public long? PlaybackSessionId => _vlcSessions.Current?.Id;

    /// <summary>Occurs when a media file finishes playing.</summary>
    public event EventHandler? MediaEnded;

    /// <summary>Occurs when VLC encounters a media playback error.</summary>
    public event EventHandler? MediaError;

    /// <summary>Occurs when the operator closed the output window directly (it is hidden, not closed).</summary>
    public event EventHandler? HiddenByUser;

    /// <summary>
    /// Gets the current display content as a BitmapSource (for images) or video snapshot (for videos).
    /// Non-blocking async version for use from the UI thread.
    /// </summary>
    public async Task<BitmapSource?> GetCurrentSnapshotAsync()
    {
        // Visibility (not IsVisible) so the operator can still preview media while the projector window is
        // hidden or disconnected. A blanked output collapses both, so the preview goes black with it.

        // If displaying an image, return the image source (no I/O needed)
        if (_imageDisplay.Visibility == Visibility.Visible && _imageDisplay.Source is BitmapSource bitmapSource)
        {
            return bitmapSource;
        }

        // If playing video, get a VLC snapshot asynchronously
        if (_videoView.Visibility == Visibility.Visible)
        {
            return await GetVideoSnapshotAsync();
        }

        return null;
    }

    /// <summary>
    /// Gets a snapshot of the current video frame as a BitmapSource, or null if no video is playing.
    /// Uses async file-wait to avoid blocking the UI thread.
    /// </summary>
    private async Task<BitmapSource?> GetVideoSnapshotAsync()
    {
        var mp = _mediaPlayer;
        if (mp == null || mp.NativeReference == IntPtr.Zero || !mp.IsPlaying)
            return null;

        // Alternate between two files so we never read a file VLC is overwriting for the next frame.
        _snapshotSlot ^= 1;
        var path = _snapshotTempPaths[_snapshotSlot];

        try
        {
            // All file work and the VLC call run off the UI thread.
            return await Task.Run(async () =>
            {
                // Remove the old frame first, so that a file that exists afterwards is known to be the new one.
                try { File.Delete(path); }
                catch (IOException) { return null; } // Still locked from a previous read; skip this frame.

                // Dispose takes the same lock, so the player cannot be freed while VLC is taking the snapshot.
                lock (_playerLock)
                {
                    if (IsDisposed || mp.NativeReference == IntPtr.Zero)
                        return null;

                    // Small explicit size: a 640x360 PNG is ~50-100 KB versus several MB at 1080p.
                    if (!mp.TakeSnapshot(0, path, AppConstants.UI.PreviewSnapshotWidth, AppConstants.UI.PreviewSnapshotHeight))
                        return null;
                }

                // VLC may still be writing the file. Wait (briefly) until it holds a complete PNG.
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    var bytes = TryReadCompletePng(path);
                    if (bytes != null)
                        return DecodePreview(bytes);
                    await Task.Delay(10);
                }

                return null;
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Video snapshot failed");
            return null;
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> if it holds a finished PNG (ends with the IEND chunk), otherwise returns null.
    /// </summary>
    private static byte[]? TryReadCompletePng(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (fs.Length < 12)
                    return null;
                bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
            }

            // A PNG ends with: length(4) "IEND"(4) CRC(4).
            var tail = bytes.AsSpan(bytes.Length - 8, 4);
            return tail.SequenceEqual("IEND"u8) ? bytes : null;
        }
        catch (IOException)
        {
            return null; // still being written
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static BitmapImage DecodePreview(byte[] bytes)
    {
        var bmp = new BitmapImage();
        using (var ms = new MemoryStream(bytes))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.DecodePixelWidth = AppConstants.UI.PreviewSnapshotWidth;
            bmp.EndInit();
        }
        bmp.Freeze();
        return bmp;
    }

    public LiveOutputWindow(LibVLC libVLC)
    {
        _libVLC = libVLC ?? throw new ArgumentNullException(nameof(libVLC));
        
        Title = "Live Output";
        Width = AppConstants.UI.DefaultLiveWindowWidth;
        Height = AppConstants.UI.DefaultLiveWindowHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.Black;
        WindowStyle = WindowStyle.None;  // Remove title bar and borders
        ResizeMode = ResizeMode.NoResize;  // Prevent resizing

        _contentGrid = new Grid
        {
            Background = Brushes.Black
        };
        // Unique per process so a second window (after recreate) never fights over the same file.
        var pid = Environment.ProcessId;
        _snapshotTempPaths = new[]
        {
            Path.Combine(Path.GetTempPath(), $"{AppConstants.Media.SnapshotPrefix}{pid}_{GetHashCode()}_a{AppConstants.Media.SnapshotExtension}"),
            Path.Combine(Path.GetTempPath(), $"{AppConstants.Media.SnapshotPrefix}{pid}_{GetHashCode()}_b{AppConstants.Media.SnapshotExtension}")
        };
        
        // Create outer grid with rows for content and progress bar
        var mainGrid = new Grid();
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Initialize MediaPlayer
        try
        {
            _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVLC);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to initialize MediaPlayer.");
            _mediaPlayer = null;
            PlayerInitError = ex.Message;
        }

        // Create VideoView for media playback
        _videoView = new VideoView
        {
            MediaPlayer = _mediaPlayer,
            Visibility = Visibility.Collapsed
        };

        // Create Image for static images
        _imageDisplay = new Image
        {
            Stretch = Stretch.Uniform,
            Visibility = Visibility.Collapsed
        };

        // Create a filename label
        _filenameLabel = new TextBlock
        {
            Text = "",
            Foreground = Brushes.White,
            FontSize = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(20)
        };

        // Add elements to content grid in z-order
        _contentGrid.Children.Add(_videoView);
        _contentGrid.Children.Add(_imageDisplay);
        _contentGrid.Children.Add(_filenameLabel);

        // Progress bar
        _progressBar = new ProgressBar
        {
            Height = AppConstants.UI.ProgressBarHeight,
            Foreground = new SolidColorBrush(AppConstants.Colors.PulseLightBlue),
            Background = Brushes.DarkGray,
            Visibility = Visibility.Collapsed
        };

        // Add to main grid
        Grid.SetRow(_contentGrid, 0);
        Grid.SetRow(_progressBar, 1);
        mainGrid.Children.Add(_contentGrid);
        mainGrid.Children.Add(_progressBar);

        Content = mainGrid;

        // Set up timer for progress updates
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(AppConstants.UI.LiveWindowTimerIntervalMs)
        };
        _timer.Tick += Timer_Tick;

        if (_mediaPlayer != null)
        {
            _mediaPlayer.EndReached += MediaPlayer_EndReached;
            _mediaPlayer.Playing += MediaPlayer_Playing;
            _mediaPlayer.EncounteredError += MediaPlayer_EncounteredError;
        }

        Closing += (s, e) =>
        {
            // Only allow the window to close if it has been explicitly disposed
            // (e.g. when the main app is shutting down). This prevents the operator
            // from accidentally closing the projection display by clicking X.
            if (!IsDisposed)
            {
                e.Cancel = true;
                Hide();  // Hide instead of close — operator can bring it back via Toggle Display
                HiddenByUser?.Invoke(this, EventArgs.Empty);
                return;
            }
            Dispose();
        };
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _vlcSessions.End(); // any VLC event still in flight now belongs to nothing

        _timer.Stop();
        _timer.Tick -= Timer_Tick;

        if (_mediaPlayer != null)
        {
            _mediaPlayer.EndReached -= MediaPlayer_EndReached;
            _mediaPlayer.Playing -= MediaPlayer_Playing;
            _mediaPlayer.EncounteredError -= MediaPlayer_EncounteredError;
        }

        try { _videoView.MediaPlayer = null; } catch { }

        lock (_playerLock)
        {
            if (_mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero)
            {
                try { _mediaPlayer.Stop(); } catch { }
                _mediaPlayer.Dispose();
            }
        }
        _currentMedia?.Dispose();
        _currentMedia = null;
        foreach (var path in _snapshotTempPaths)
        {
            try { File.Delete(path); } catch { /* cleaned up at next startup */ }
        }
        GC.SuppressFinalize(this);
    }

    // VLC raises these on its own thread. Each captures the session current at that moment and posts (never
    // blocks) to the UI thread, so a callback can never deadlock with a Stop() running on the UI thread.

    private void MediaPlayer_EndReached(object? sender, EventArgs e)
    {
        var session = _vlcSessions.Current;
        if (session == null)
        {
            Serilog.Log.Debug("Ignored EndReached from media that was being stopped");
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (IsDisposed || !_vlcSessions.IsCurrent(session))
            {
                Serilog.Log.Debug("Ignored stale EndReached ({Session})", session);
                return;
            }
            _vlcSessions.End();
            _isPlaying = false;
            _progressBar.Visibility = Visibility.Collapsed;
            _timer.Stop();
            MediaEnded?.Invoke(this, EventArgs.Empty);
        });
    }

    private void MediaPlayer_Playing(object? sender, EventArgs e)
    {
        var session = _vlcSessions.Current;
        if (session == null)
            return;

        // VLC sometimes resets the volume as playback starts; apply it again shortly after, but only while this
        // is still the same playback, so a late update can never change the next item's volume. Media that was
        // blanked or paused while still opening only starts now, so it is silenced and paused again here.
        // Runs off the VLC thread: calling back into VLC from its own event can deadlock.
        Task.Run(async () =>
        {
            try
            {
                ApplyPlaybackStateIfCurrent(session);
                await Task.Delay(150);
                ApplyPlaybackStateIfCurrent(session);
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { Serilog.Log.Debug(ex, "Delayed volume set failed"); }
        });
    }

    private void ApplyPlaybackStateIfCurrent(Services.PlaybackSessionGate.Session session)
    {
        lock (_playerLock)
        {
            if (IsDisposed || !_vlcSessions.IsCurrent(session)
                || _mediaPlayer == null || _mediaPlayer.NativeReference == IntPtr.Zero)
                return;

            _mediaPlayer.Volume = _hold.EffectiveVolume;
            if (_hold.ShouldHoldPaused)
            {
                _mediaPlayer.SetPause(true);
                Serilog.Log.Debug("Re-paused media that started after Blank/Pause ({Session})", session);
            }
        }
    }

    private void MediaPlayer_EncounteredError(object? sender, EventArgs e)
    {
        var session = _vlcSessions.Current;
        if (session == null)
        {
            Serilog.Log.Warning("Ignored a VLC error from media that was being stopped");
            return;
        }

        Serilog.Log.Error("MediaPlayer encountered an error playback of {Path}", _currentMediaPath);
        Dispatcher.BeginInvoke(() =>
        {
            // An error from earlier media must not stop what the operator has selected since.
            if (IsDisposed || !_vlcSessions.IsCurrent(session))
            {
                Serilog.Log.Warning("Ignored stale VLC error ({Session})", session);
                return;
            }
            _vlcSessions.End();
            _isPlaying = false;
            _timer.Stop();
            _progressBar.Visibility = Visibility.Collapsed;
            MediaError?.Invoke(this, EventArgs.Empty);
        });
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero && _mediaPlayer.Length > 0)
        {
            var progress = (double)_mediaPlayer.Time / _mediaPlayer.Length;
            _progressBar.Value = progress * 100;
        }
    }

    /// <summary>
    /// Displays the specified media file. Detects if it is an image or video based on file extension.
    /// </summary>
    /// <param name="filePath">The absolute path to the media file.</param>
    /// <returns>
    /// False when the media could not be started; the window is then cleared. Failures discovered later
    /// (for example an image that turns out to be corrupt) are reported through <see cref="MediaError"/>,
    /// which is always raised after this method has returned.
    /// </returns>
    public bool ShowMedia(string filePath)
    {
        _isPlaying = false;
        _timer.Stop();
        _hold.Release(); // new media is intentional playback: lift any blank or pause

        // Failures detectable right now are returned, not raised as MediaError: raising the event
        // synchronously would reach the ViewModel before it has marked the item as playing.
        if (string.IsNullOrWhiteSpace(filePath) || !MediaConstants.IsSupported(filePath) || !Services.FileProbe.Exists(filePath))
        {
            Stop();
            return false;
        }

        _currentMediaPath = filePath;
        var mediaVersion = ++_mediaVersion;

        if (MediaConstants.IsImage(filePath))
        {
            _ = ShowImageAsync(filePath, mediaVersion);
            return true;
        }

        if (PlayVideo(filePath))
            return true;

        Stop();
        return false;
    }

    private async Task ShowImageAsync(string imagePath, int mediaVersion)
    {
        try
        {
            // Ensure any currently playing video/audio is stopped. Ending the session first means the old
            // video's EndReached cannot arrive afterwards and clear this image.
            _vlcSessions.End();
            if (_mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero)
            {
                _mediaPlayer.Stop();
            }

            _videoView.Visibility = Visibility.Collapsed;
            _imageDisplay.Visibility = Visibility.Visible;
            _filenameLabel.Visibility = Visibility.Collapsed;
            _progressBar.Visibility = Visibility.Collapsed;

            // Release the previous image source to free memory before loading a new one
            _imageDisplay.Source = null;

            // Prevent UI freeze from disk I/O by reading the file bytes asynchronously
            byte[] fileBytes = await File.ReadAllBytesAsync(imagePath);

            // Race-condition guard: if the operator loaded a different media item
            // while we were suspended at the await, discard this stale result.
            if (_currentMediaPath != imagePath || _mediaVersion != mediaVersion) return;

            // Decode at the projector's real pixel width (sharp on 4K) but cap it so huge photos cannot exhaust memory.
            var decodeWidth = GetImageDecodeWidth();
            var bitmap = await Task.Run(() =>
            {
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(fileBytes))
                {
                    bmp.BeginInit();
                    bmp.StreamSource = ms;
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = decodeWidth;
                    bmp.EndInit();
                }
                bmp.Freeze();  // Required to hand the bitmap back to the UI thread.
                return bmp;
            });

            if (_currentMediaPath != imagePath || _mediaVersion != mediaVersion) return;

            _imageDisplay.Source = bitmap;
            _isPlaying = false;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to load image at {Path}", imagePath);

            // A failure for an image the operator has already moved past must not stop what is showing now.
            if (_mediaVersion != mediaVersion) return;

            Stop();

            // Post the event so it always arrives after ShowMedia's caller has finished updating its state,
            // and drop it if new media was started in the meantime.
            var stoppedVersion = _mediaVersion;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_mediaVersion == stoppedVersion)
                    MediaError?.Invoke(this, EventArgs.Empty);
            });
        }
    }

    private int GetImageDecodeWidth()
    {
        const int minWidth = 1920, maxWidth = 7680;
        try
        {
            var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var pixels = (int)Math.Round(ActualWidth * (scale > 0 ? scale : 1));
            return Math.Clamp(pixels, minWidth, maxWidth);
        }
        catch
        {
            return minWidth;
        }
    }

    private bool PlayVideo(string videoPath)
    {
        if (_libVLC == null || _mediaPlayer == null || _mediaPlayer.NativeReference == IntPtr.Zero)
        {
            // No dialog here: this can be reached from the phone remote, and a modal box would block the operator.
            // The caller reports the failure (see MainViewModel.PlaybackFailed).
            Serilog.Log.Error("Video playback is unavailable because the VLC media player failed to initialize.");
            return false;
        }

        _imageDisplay.Visibility = Visibility.Collapsed;
        _filenameLabel.Visibility = Visibility.Collapsed;
        _videoView.Visibility = Visibility.Visible;
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.Value = 0;

        // End the old session first: EndReached/error events VLC raises while the old media stops are ignored.
        _vlcSessions.End();
        try { _mediaPlayer.Stop(); } catch (Exception ex) { Serilog.Log.Debug(ex, "Stopping previous media failed"); }
        _currentMedia?.Dispose();
        _currentMedia = null;

        // The old media has fully stopped (Stop is synchronous), so events from here on belong to the new one.
        var session = _vlcSessions.Begin();
        bool started;
        try
        {
            _currentMedia = new Media(_libVLC, videoPath, FromType.FromPath);
            // Restores sound after a blank; re-applied when VLC reports Playing.
            _mediaPlayer.Volume = _hold.EffectiveVolume;
            started = _mediaPlayer.Play(_currentMedia);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "VLC threw starting {Path}", videoPath);
            started = false;
        }

        if (!started)
        {
            if (_vlcSessions.IsCurrent(session))
                _vlcSessions.End();
            Serilog.Log.Error("VLC refused to start {Path}", videoPath);
            return false; // ShowMedia clears the window and reports the failure
        }

        _isPlaying = true;
        _timer.Start();
        return true;
    }

    /// <summary>
    /// Pauses playback. Safe to repeat: it never resumes (VLC's own Pause() toggles). Media that is still
    /// opening is paused as soon as VLC reports that it has started. Only <see cref="Play"/> resumes.
    /// </summary>
    public void Pause()
    {
        _hold.RequestPause();
        _isPlaying = false;

        var mp = _mediaPlayer;
        if (mp != null && mp.NativeReference != IntPtr.Zero)
        {
            try { mp.SetPause(true); }
            catch (Exception ex) { Serilog.Log.Debug(ex, "Pause request failed"); }
        }
    }

    public bool Resume()
    {
        // Check _mediaPlayer for null before accessing properties
        var mp = _mediaPlayer;
        if (mp != null && mp.NativeReference != IntPtr.Zero)
        {
            _hold.Release(); // before Play: the Playing event must not pause it again

            // Resuming after a pause or blank continues the same session; after an end it needs a new one.
            if (_vlcSessions.Current == null)
                _vlcSessions.Begin();

            mp.Volume = _hold.EffectiveVolume; // sound was silenced by Blank
            if (!mp.Play())
            {
                Serilog.Log.Warning("VLC refused to resume {Path}", _currentMediaPath);
                // Clear the screen and end the session so the projector matches the operator UI,
                // which treats a failed resume as stopped. Stop() also ends any session begun above.
                Stop();
                return false;
            }

            RestoreVisibility();
            _isPlaying = true;
            _timer.Start();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Stops the currently playing media and clears the display.
    /// </summary>
    public void Stop()
    {
        // Capture reference to avoid race conditions
        var mp = _mediaPlayer;
        _vlcSessions.End(); // events raised while stopping must not reach the ViewModel later
        _hold.Release();
        if (mp != null && mp.NativeReference != IntPtr.Zero)
        {
            mp.Stop();
        }
        _isPlaying = false;
        _mediaVersion++;
        _currentMediaPath = null;
        _timer.Stop();
        _progressBar.Visibility = Visibility.Collapsed;
        
        _videoView.Visibility = Visibility.Collapsed;
        _imageDisplay.Visibility = Visibility.Collapsed;
        _imageDisplay.Source = null;
        _filenameLabel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Blanks the display: hides all content and silences and pauses media. The blank is recorded first, so
    /// media that is still opening or buffering (which VLC cannot pause yet) is silenced and paused the moment
    /// it starts. The intended volume is kept and restored by intentional playback.
    /// </summary>
    public void Blank()
    {
        _hold.Blank();

        var mp = _mediaPlayer;
        if (mp != null && mp.NativeReference != IntPtr.Zero)
        {
            try
            {
                mp.Volume = 0;
                mp.SetPause(true); // explicit, so blanking an already paused item never resumes it
            }
            catch (Exception ex) { Serilog.Log.Debug(ex, "Blank could not silence media"); }
        }

        _isPlaying = false;
        _mediaVersion++;
        _timer.Stop();

        _videoView.Visibility = Visibility.Collapsed;
        _imageDisplay.Visibility = Visibility.Collapsed;
        _filenameLabel.Visibility = Visibility.Collapsed;
        _progressBar.Visibility = Visibility.Collapsed;
    }

    public void Seek(double position)
    {
        if (_mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero
            && _mediaPlayer.IsSeekable && _mediaPlayer.Length > 0)
        {
            try
            {
                _mediaPlayer.Time = (long)(position * _mediaPlayer.Length);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Error seeking in LiveOutputWindow");
            }
        }
    }

    public ProgressInfo? GetProgress()
    {
        if (_mediaPlayer == null || _mediaPlayer.NativeReference == IntPtr.Zero)
            return null;

        try
        {
            var length = _mediaPlayer.Length;
            var time = _mediaPlayer.Time;

            if (length <= 0) return null;

            var totalSeconds = length / 1000.0;
            var currentSeconds = time / 1000.0;

            return new ProgressInfo
            {
                ProgressPercent = totalSeconds > 0 ? (currentSeconds / totalSeconds) * 100 : 0,
                CurrentTime = TimeSpan.FromSeconds(currentSeconds),
                Duration = TimeSpan.FromSeconds(totalSeconds)
            };
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Error getting progress in LiveOutputWindow");
            return null;
        }
    }

    public bool Play()
    {
        if (_currentMediaPath == null)
            return false;

        if (MediaConstants.IsImage(_currentMediaPath))
        {
            // Image not loaded (yet, or it was released): load it again.
            if (_imageDisplay.Source == null)
                return ShowMedia(_currentMediaPath);

            _hold.Release();
            RestoreVisibility();
            _isPlaying = false;
            return true;
        }

        if (_mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero)
        {
            return Resume();
        }

        return ShowMedia(_currentMediaPath);
    }

    private void RestoreVisibility()
    {
        if (_currentMediaPath == null) return;

        if (MediaConstants.IsImage(_currentMediaPath))
        {
            _imageDisplay.Visibility = Visibility.Visible;
            _videoView.Visibility = Visibility.Collapsed;
            _progressBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            _imageDisplay.Visibility = Visibility.Collapsed;
            _videoView.Visibility = Visibility.Visible;
            _progressBar.Visibility = Visibility.Visible;
        }
    }

    public void ShowBlank()
    {
        Blank();
    }

    public void SetVolume(double volume)
    {
        // Recorded even while blanked; the player stays silent until intentional playback.
        _hold.SetTargetVolume((int)(Math.Clamp(volume, 0.0, 1.0) * 100));
        if (_mediaPlayer != null && _mediaPlayer.NativeReference != IntPtr.Zero)
        {
            _mediaPlayer.Volume = _hold.EffectiveVolume;
        }
    }

    /// <summary>Gets a value indicating whether media is currently playing.</summary>
    public bool IsPlaying => _isPlaying;

    public string? CurrentMediaPath => _currentMediaPath;

    /// <summary>
    /// Toggles the window between maximized and normal state.
    /// </summary>
    public void ToggleFullscreen()
    {
        WindowState = (WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
    }

    /// <summary>
    /// Sets the window to maximized or normal state.
    /// </summary>
    public void SetFullscreen(bool fullscreen)
    {
        WindowState = fullscreen ? WindowState.Maximized : WindowState.Normal;
    }
}
