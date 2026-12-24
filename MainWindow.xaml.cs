using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using Serilog;
using ChurchDisplayApp.Services;
using ChurchDisplayApp.ViewModels;
using ChurchDisplayApp.Models;
using ChurchDisplayApp.Interfaces;
using LibVLCSharp.Shared;

namespace ChurchDisplayApp;


public partial class MainWindow : Window, IDisplayController, IDisplayRecoveryHost
{
    private readonly AppSettings _settings;
    private readonly LivePreviewController _livePreview;
    private readonly RemoteControlCoordinator _remoteControl;
    // PHASE 2: Nullable — set asynchronously when VLC init completes
    private LibVLC? _libVLC;
    private LiveOutputWindow? _liveWindow;
    private MediaControlService? _mediaControlService;

    private readonly PlaylistManager _playlistManager = new();
    public PlaylistManager PlaylistManager => _playlistManager;
    public MainViewModel? ViewModel { get; private set; }
    private readonly MonitorService _monitorService = new();

    // Projector output state. _outputWanted is the operator's intent (SHOW / HIDE DISPLAY); the window may
    // still be hidden while the projector is disconnected. Only one placement runs at a time.
    private DisplayRecoveryService? _displayRecovery;
    private bool _outputWanted = true;
    private bool _singleScreenTestMode;       // operator opted in, this session only
    private bool _singleScreenOutputActive;   // output currently shown as a small test window on this screen
    private readonly SemaphoreSlim _placementLock = new(1, 1);
    private string? _lastProjectorMessage;

    // Shared projector status (Phase 5): read by the indicator, the preview and the display-sleep guard.
    private readonly ProjectorDisplayState _displayState = new();
    private ProjectorLink _projectorLink = ProjectorLink.Unknown;
    private int? _projectorWidth, _projectorHeight;
    private DispatcherTimer? _projectorStatusTimer;
    private DisplayPowerService? _displayPower;
    private bool _resetInProgress;
    private System.Windows.Threading.DispatcherTimer? _progressUpdateTimer;
    private AmenResolveService? _amenResolveService;
    private PlaylistDragDropManager? _playlistDragDropManager;
    private DispatcherTimer? _mediaPulseTimer;
    private double _mediaPulseOpacity = 0.3;
    private int _mediaPulseDirection = 1;
    private readonly SolidColorBrush _mediaPulseBrush = new SolidColorBrush(AppConstants.Colors.PulseLightBlue);
    private bool _isClosing = false;
    private Task? _amenTask;
    // One Amen request at a time: a new Amen, or Play/Stop/Blank/Next/Previous, cancels the pending delay and
    // the playing chord of any earlier request.
    private readonly SupersedingRequestGate _amenRequests = new();
    // Only the newest playlist open (or add) applies its result.
    private readonly SupersedingRequestGate _playlistLoads = new();

    private const string BaseTitle = "Church Display Control";
    private DispatcherTimer? _statusTimer;
    private readonly DispatcherTimer _autosaveTimer;
    private (PlaylistItem Item, int Index)? _lastRemoved;

    // PHASE 2: VLC readiness tracking
    private volatile bool _vlcReady = false;

    // A playlist the app was asked to open (double-clicked in File Explorer) before startup finished.
    private string? _pendingShellPlaylist;
    // False until the startup crash-recovery offer has been answered; File Explorer requests wait for it.
    private bool _startupRecoveryHandled;
    private bool _vlcInitFailed = false;
    private string? _vlcInitError;

    // PHASE 2: Cancellation support — prevents native resource leaks if app
    // is closed while VLC is still initializing on the background thread.
    private CancellationTokenSource? _vlcInitCts;
    private Task? _vlcInitTask;

    // PHASE 2: Event to signal App.xaml.cs that init is complete (success OR failure).
    // Named "InitializationComplete" (not "VlcReady") because it fires on both paths.
    public event EventHandler? InitializationComplete;

    public MainWindow()
    {
        StartupProfiler.Instance.StartPhase("MainWindowInit");
        StartupProfiler.Instance.StartPhase("AppSettingsLoad");
        _settings = AppSettings.Current;
        StartupProfiler.Instance.EndPhase("AppSettingsLoad");

        InitializeComponent();
        _remoteControl = new RemoteControlCoordinator(Dispatcher, this);
        LoadingStatusText.Text = "Initializing application...";

        // Bind playlist (works immediately — no VLC dependency)
        PlaylistListBox.ItemsSource = _playlistManager.Items;

        // Keep the window title / playlist header in step with the playlist's name and unsaved state.
        _playlistManager.IsDirtyChanged += (s, e) => UpdatePlaylistTitle();
        _playlistManager.CurrentFilePathChanged += (s, e) => UpdatePlaylistTitle();
        _playlistManager.Items.CollectionChanged += (s, e) => UpdatePlaylistTitle();

        // Crash recovery: snapshot an unsaved playlist every 30 seconds.
        _playlistManager.RecoveryPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppConstants.Storage.AppDataFolderName,
            AppConstants.Storage.RecoveryFileName);
        // A snapshot left by a crash is protected (not autosaved over, replaced or deleted) until the
        // operator has restored or declined it.
        _playlistManager.HoldExistingRecovery();
        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _autosaveTimer.Tick += (s, e) =>
        {
            if (_playlistManager.IsDirty)
                _playlistManager.SaveRecovery();
        };
        _autosaveTimer.Start();

        // A USB drive may have been plugged in or removed while another window had focus.
        Activated += async (s, e) => await _playlistManager.RefreshMissingAsync();

        Closing += MainWindow_Closing;
        SizeChanged += MainWindow_SizeChanged;

        // PHASE 2: Set a minimal DataContext so XAML bindings don't throw.
        // This is a temporary placeholder until the real ViewModel is created.
        DataContext = new LoadingPlaceholderViewModel();

        _playlistDragDropManager = new PlaylistDragDropManager(PlaylistListBox, _playlistManager, () => { },
            (files, index) => AddFilesCheckedAsync(files, index));

        // Live preview (safe before VLC is ready — it shows "Loading..." until the live window exists)
        _livePreview = new LivePreviewController(() => _liveWindow, PreviewImage, PreviewLabel, _displayState);
        _livePreview.Start();

        // Projector status indicator and display-sleep guard (Phases 5–6). The timer catches changes that have
        // no event of their own, such as blanking from the phone remote.
        _displayPower = new DisplayPowerService();
        _displayState.Changed += (s, e) => ApplyProjectorStatusToUi();
        _projectorStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _projectorStatusTimer.Tick += (s, e) => RefreshProjectorStatus();
        _projectorStatusTimer.Start();
        ApplyProjectorStatusToUi();

        // PHASE 2: Start VLC initialization on a background thread.
        // Store the task and CTS so we can cancel it during shutdown.
        _vlcInitCts = new CancellationTokenSource();
        _vlcInitTask = InitializeVlcAsync(_vlcInitCts.Token);

        StartupProfiler.Instance.EndPhase("MainWindowInit");
    }

    /// <summary>
    /// PHASE 2: Initializes VLC on a background thread, then dispatches back
    /// to the UI thread to create the ViewModel and LiveOutputWindow.
    /// </summary>
    /// <param name="ct">Cancellation token — set when app is closing to prevent resource leaks.</param>
    private async Task InitializeVlcAsync(CancellationToken ct)
    {
        LibVLC? libVLC = null;
        try
        {
            // --- Step A: Heavy VLC init on background thread ---
            // Core.Initialize() loads native libraries and can take 1-3 seconds.
            // new LibVLC() creates the engine instance.
            // These MUST run on the same thread (VLC thread affinity requirement).
            libVLC = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();

                StartupProfiler.Instance.StartPhase("AssemblyLoad");
                try
                {
                    var vlcAssembly = System.Runtime.Loader.AssemblyLoadContext.Default
                        .LoadFromAssemblyName(new System.Reflection.AssemblyName("LibVLCSharp"));
                }
                catch
                {
                    System.Diagnostics.Debug.WriteLine("[VLC] Explicit assembly load failed, using default");
                }
                StartupProfiler.Instance.EndPhase("AssemblyLoad");

                StartupProfiler.Instance.StartPhase("VlcInitialization");
                // BeginInvoke (non-blocking) to avoid deadlock: the UI thread may
                // be blocked by _vlcInitTask.Wait() during shutdown.  Invoke() would
                // deadlock because both threads would wait on each other.
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() => LoadingStatusText.Text = "Loading media engine...");

                LibVLCSharp.Shared.Core.Initialize();

                ct.ThrowIfCancellationRequested();

                var vlcOptionsList = new List<string>
                {
                    "--no-osd",
                    "--no-video-title-show",
                    "--no-snapshot-preview",
                    "--aout=directsound"
                };

                if (!string.IsNullOrWhiteSpace(_settings.VlcAudioDevice))
                {
                    vlcOptionsList.Add($"--directx-audio-device={_settings.VlcAudioDevice}");
                }

                var libVlc = new LibVLC(vlcOptionsList.ToArray());

                // Subscribe to VLC log on background thread (logging is thread-safe)
                libVlc.Log += (sender, e) =>
                {
                    var message = $"[VLC/{e.Module}] {e.Message}";
                    switch (e.Level)
                    {
                        case LogLevel.Error:   Log.Error(message);   break;
                        case LogLevel.Warning: Log.Warning(message); break;
                        default:               Log.Debug(message); break;
                    }
                };

                return libVlc;
            }, ct);

            // Check cancellation before dispatching to UI thread
            ct.ThrowIfCancellationRequested();

            // --- Step B: Dispatch back to UI thread for WPF object creation ---
            await Dispatcher.BeginInvoke(() =>
            {
                // RELIABILITY FIX #1: If the app is shutting down after
                // VLC was created on the background thread but before we got here,
                // we MUST dispose the newly-created LibVLC instance to prevent
                // a native resource leak.
                if (_isClosing || ct.IsCancellationRequested)
                {
                    libVLC.Dispose();
                    return;
                }

                _libVLC = libVLC;

                if (!string.IsNullOrWhiteSpace(_settings.VlcAudioDevice))
                {
                    Log.Information("VLC audio device override: {Device}", _settings.VlcAudioDevice);
                }

                // Create LiveOutputWindow (must be on UI thread — it's a WPF Window)
                StartupProfiler.Instance.StartPhase("LiveOutputWindow");
                LoadingStatusText.Text = "Configuring display output...";
                _liveWindow = new LiveOutputWindow(_libVLC);
                StartupProfiler.Instance.EndPhase("LiveOutputWindow");

                // Without a media player nothing but images can play: do not report Ready. Release the window
                // now (Retry releases LibVLC) so a retry starts from a clean state with one player.
                if (!_liveWindow.IsPlayerAvailable)
                {
                    var reason = _liveWindow.PlayerInitError ?? "the player could not be created";
                    var failed = _liveWindow;
                    _liveWindow = null;
                    failed.Dispose();
                    try { failed.Close(); } catch (InvalidOperationException) { /* never shown */ }
                    Log.Error("VLC media player could not be created: {Reason}", reason);
                    ShowMediaEngineFailure($"The video and audio player could not be created.\n\n{reason}");
                    return;
                }

                // Create MediaControlService and ViewModel
                _mediaControlService = new MediaControlService(_liveWindow, _settings);
                _mediaControlService.MediaStateChanged += (s, e) =>
                {
                    if (_mediaControlService.IsPlaying()) StartMediaPulseAnimation();
                    else StopMediaPulseAnimation();
                };

                ViewModel = new MainViewModel(_playlistManager, _mediaControlService, _settings);
                DataContext = ViewModel;

                StartupProfiler.Instance.EndPhase("VlcInitialization");

                // Operator actions from the desktop or the remote cancel a pending or playing Amen.
                ViewModel.TransportCommandIssued += (s, e) => CancelAmen();
                ViewModel.PlaybackFailed += (s, message) => ShowStatus(message, isError: true);

                // Subscribe to playback lifecycle events
                _liveWindow.MediaEnded += (s, e) => ViewModel.HandleMediaEnded();
                _liveWindow.MediaError += (s, e) =>
                {
                    Log.Warning("Live output media error detected. Forcing ViewModel stop-state reconciliation.");
                    ViewModel.HandleMediaError();
                };

                _liveWindow.StateChanged += LiveWindow_StateChanged;
                _liveWindow.HiddenByUser += LiveWindow_HiddenByUser;

                // Restore sidebar width
                ApplySavedSidebarWidth();

                // Watch for the projector being unplugged, powered on later, or changing resolution.
                // Created before the first placement, so that a failed start can be retried.
                _displayRecovery?.Dispose();
                _displayRecovery = new DisplayRecoveryService(this, work => Dispatcher.InvokeAsync(work).Task.Unwrap());

                // Projector output: shown only after it is verified to be on the projector, never over these
                // controls. With one screen it stays hidden until a projector appears.
                _liveWindow.ShowBlank();
                _outputWanted = true;
                _ = ApplyProjectorOutputSafeAsync("startup", MonitorAsk.IfNeeded, forceStatus: false);

                // Start progress update timer
                _progressUpdateTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(AppConstants.UI.ProgressUpdateIntervalMs)
                };
                _progressUpdateTimer.Tick += (s, args) => ViewModel.UpdateProgress();
                _progressUpdateTimer.Start();

                LoadingStatusText.Text = "Starting remote control...";
                // Start remote control server
                _ = StartRemoteControlAsync();

                // Initialize AmenResolveService
                var soundFontPath = System.IO.Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    AppConstants.Media.SoundsDirectory,
                    AppConstants.Media.SoundFontFileName);
                if (System.IO.File.Exists(soundFontPath))
                {
                    _amenResolveService = new AmenResolveService(soundFontPath);
                    _ = _amenResolveService.PreloadAsync(); // so the first Amen press has no delay
                }
                else
                {
                    Log.Warning("SoundFont file not found at {Path}. Amen resolve feature will be unavailable.", soundFontPath);
                }

                // RELIABILITY FIX #6: Set _vlcReady LAST, after ALL post-init work
                // is complete. This ensures no code path can observe "VLC is ready"
                // before the remote control server, amen service, timers, etc. are running.
                _vlcReady = true;
                LoadingStatusText.Text = "Ready!";
                LoadingOverlay.Visibility = Visibility.Collapsed;

                // Signal App.xaml.cs to close splash (if still visible)
                InitializationComplete?.Invoke(this, EventArgs.Empty);

                Log.Information("VLC initialization complete — media engine ready.");

                if (_settings.LoadNotice != null)
                    ShowStatus(_settings.LoadNotice, isError: true);

                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    // Unsaved work from a crash is dealt with first. A playlist opened from File Explorer is
                    // remembered meanwhile and opened afterwards, through the usual save-changes prompt, so
                    // it can never silently replace the recovered work.
                    OfferPlaylistRecovery();
                    _startupRecoveryHandled = true;

                    var pending = _pendingShellPlaylist;
                    _pendingShellPlaylist = null;
                    if (pending != null)
                        OpenPlaylistFromShell(pending);
                }));
            });
        }
        catch (OperationCanceledException)
        {
            // RELIABILITY FIX #1: App is shutting down during VLC init.
            // Dispose any LibVLC created on the background thread that wasn't
            // consumed by the UI thread dispatcher callback.
            libVLC?.Dispose();
            Log.Information("VLC initialization cancelled — app is shutting down.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to initialize VLC media engine");

            await Dispatcher.BeginInvoke(() =>
            {
                // RELIABILITY FIX #5: Check _isClosing here too.
                if (_isClosing)
                {
                    InitializationComplete?.Invoke(this, EventArgs.Empty);
                    return;
                }

                ShowMediaEngineFailure($"Media engine failed to load.\n\n{ex.Message}");
            });
        }
    }

    /// <summary>
    /// Leaves the loading overlay in its failed state with Retry available. Never reports Ready.
    /// Call on the UI thread.
    /// </summary>
    private void ShowMediaEngineFailure(string message)
    {
        _vlcReady = false;
        _vlcInitFailed = true;
        _vlcInitError = message;

        // Show error state in the loading overlay
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingStatusText.Text = $"{message}\n\nCheck that the Microsoft Visual C++ Redistributable (x64) is installed, then press Retry.";

        // Hide progress bar, show the pre-declared retry button
        LoadingProgressBar.Visibility = Visibility.Collapsed;
        LoadingRetryButton.Visibility = Visibility.Visible;

        // Signal splash to close even on failure
        InitializationComplete?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// PHASE 2: Handles the Retry button click when VLC init fails.
    /// Re-triggers VLC initialization with a fresh CancellationToken.
    /// </summary>
    private void LoadingRetryButton_Click(object sender, RoutedEventArgs e)
    {
        // RELIABILITY FIX #2: Cancel any previous init attempt before retrying.
        _vlcInitCts?.Cancel();
        _vlcInitCts?.Dispose();

        // Tear down anything the failed attempt left behind so the retry does not leak native handles
        // or leave a stale black window on the projector.
        _progressUpdateTimer?.Stop();
        _progressUpdateTimer = null;
        _displayRecovery?.Dispose();
        _displayRecovery = null;
        if (_liveWindow != null)
        {
            _liveWindow.Dispose();
            _liveWindow.Close(); // allowed now that it is disposed
            _liveWindow = null;
        }
        _mediaControlService = null;
        _libVLC?.Dispose();
        _libVLC = null;

        // Reset error state
        _vlcInitFailed = false;
        _vlcInitError = null;

        // Restore loading overlay to its initial visual state
        LoadingStatusText.Text = "Retrying...";
        LoadingProgressBar.Visibility = Visibility.Visible;
        LoadingRetryButton.Visibility = Visibility.Collapsed;

        // Start a fresh VLC init attempt with a new CancellationToken
        _vlcInitCts = new CancellationTokenSource();
        _vlcInitTask = InitializeVlcAsync(_vlcInitCts.Token);
    }


    private async Task StartRemoteControlAsync()
    {
        StartupProfiler.Instance.StartPhase("KestrelStart");

        var port = await _remoteControl.StartAsync();
        if (port is int activePort)
        {
            _remotePort = activePort;
            await RefreshRemoteAddressAsync();

            // Wi-Fi reconnects, cable changes and VPNs change this PC's address; keep the QR code current.
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        else
        {
            RemoteUrlText.Text = "Remote control unavailable";
            RemoteUrlText.ToolTip =
                $"Ports {AppConstants.Network.RemoteControlPortPreferred} and {AppConstants.Network.RemoteControlPortFallback} are in use or blocked. " +
                "Try running as administrator or closing other applications.";
            RemoteQrImage.Source = null;
        }

        StartupProfiler.Instance.EndPhase("KestrelStart");
        StartupProfiler.Instance.DumpSummary();
    }

    private int? _remotePort;
    private string? _remoteHostChoice;          // address the operator picked; kept only while it exists
    private DispatcherTimer? _networkChangeTimer;

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        // Raised on a background thread, often several times in a burst: wait for it to settle.
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing) return;
            _networkChangeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _networkChangeTimer.Stop();
            _networkChangeTimer.Tick -= NetworkChangeTimer_Tick;
            _networkChangeTimer.Tick += NetworkChangeTimer_Tick;
            _networkChangeTimer.Start();
        });
    }

    private async void NetworkChangeTimer_Tick(object? sender, EventArgs e)
    {
        _networkChangeTimer?.Stop();
        if (_isClosing) return;
        Log.Information("Network changed; refreshing the remote address");
        await RefreshRemoteAddressAsync();
    }

    /// <summary>
    /// Picks the address phones should use (best physical adapter, or the operator's choice while it is still
    /// present), shows it with its QR code, offers the other plausible addresses on right-click, and checks
    /// that this PC can reach its own remote there.
    /// </summary>
    private async Task RefreshRemoteAddressAsync()
    {
        if (_remotePort is not int port) return;

        var ranked = await Task.Run(RemoteControlCoordinator.GetCandidateAddresses);
        if (_remoteHostChoice != null && !ranked.Any(a => a.Address == _remoteHostChoice))
            _remoteHostChoice = null; // that network is gone

        var host = _remoteHostChoice ?? ranked.FirstOrDefault()?.Address ?? Environment.MachineName;
        var url = RemoteControlCoordinator.BuildUrl(host, port);
        RemoteUrlText.Text = url;
        RemoteQrImage.Source = RemoteControlCoordinator.CreateQrImage(url);

        // Right-click the QR code or address to choose another network (e.g. Ethernet vs Wi-Fi).
        var choices = NetworkAddressRanker.PlausibleChoices(ranked);
        var menu = new ContextMenu();
        foreach (var choice in choices)
        {
            var item = new MenuItem
            {
                Header = $"{choice.Address}  ({choice.AdapterName})",
                IsCheckable = true,
                IsChecked = choice.Address == host
            };
            var address = choice.Address;
            item.Click += async (s, a) =>
            {
                _remoteHostChoice = address;
                await RefreshRemoteAddressAsync();
            };
            menu.Items.Add(item);
        }
        RemoteQrImage.ContextMenu = choices.Count > 1 ? menu : null;
        RemoteUrlText.ContextMenu = RemoteQrImage.ContextMenu;

        var reachable = await RemoteControlCoordinator.SelfCheckAsync(url);
        if (RemoteUrlText.Text != url) return; // a newer refresh has taken over

        var hint = choices.Count > 1 ? "\nRight-click to use a different network address." : "";
        RemoteUrlText.ToolTip = reachable
            ? $"Open this address on a phone on the same Wi-Fi.{hint}"
            : $"This computer could not reach its own remote at {url}. The address may be wrong or blocked.{hint}";
        if (reachable)
            RemoteUrlText.ClearValue(TextBlock.ForegroundProperty); // back to the style's colour
        else
            RemoteUrlText.Foreground = Brushes.Firebrick;
        if (!reachable)
            Log.Warning("Remote self-check failed for {Url}", url);
    }

    /// <summary>
    /// Configures a FileDialog's InitialDirectory based on user settings.
    /// Prefers the playlist directory for playlist operations, otherwise uses media directory.
    /// </summary>
    private void ConfigureDialogDirectory(Microsoft.Win32.FileDialog dlg, bool preferPlaylistDir = false)
    {
        if (preferPlaylistDir && !string.IsNullOrEmpty(_settings.LastPlaylistDirectory) && Directory.Exists(_settings.LastPlaylistDirectory))
        {
            dlg.InitialDirectory = _settings.LastPlaylistDirectory;
        }
        else if (!string.IsNullOrEmpty(_settings.LastMediaDirectory) && Directory.Exists(_settings.LastMediaDirectory))
        {
            dlg.InitialDirectory = _settings.LastMediaDirectory;
        }
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isClosing)
        {
            e.Cancel = false;
            return;
        }

        if (!ConfirmDiscardOrSavePlaylist())
        {
            e.Cancel = true;
            return;
        }

        // Prevent immediate close to allow for cleanup
        e.Cancel = true;
        _isClosing = true;

        // The operator has either saved or chosen to discard, so the crash-recovery snapshot is obsolete.
        _autosaveTimer.Stop();
        _playlistManager.DeleteRecovery();

        // PHASE 2 RELIABILITY FIX #1: Cancel VLC init if it's still running.
        // This prevents a race where VLC is created on the background thread
        // after the user closes the app, leaking native resources.
        _vlcInitCts?.Cancel();

        // Wait for VLC init to finish (or cancel).  Use await instead of
        // .Wait() to avoid deadlock: if VLC init is blocked on a
        // Dispatcher.BeginInvoke callback, the UI thread must remain free
        // to process that callback.
        try
        {
            if (_vlcInitTask != null)
                await Task.WhenAny(_vlcInitTask, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        catch (Exception ex) when (ex is OperationCanceledException or AggregateException)
        {
            // Cancellation is expected during shutdown
        }

        try
        {
            Log.Information("Main window closing (Orderly Shutdown initiated)...");

            // 1. Save settings (window state, etc.)
            try
            {
                if (ActualWidth > 0)
                {
                    var sidebarWidth = RootGrid.ColumnDefinitions[0].ActualWidth;
                    _settings.MainWindowLeftColumnProportion = sidebarWidth / ActualWidth;
                }
                
                // Ensure any pending changes are saved immediately
                _settings.SaveImmediate(force: true);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not save settings during shutdown");
            }

            // 2. Stop background services
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _networkChangeTimer?.Stop();
            _livePreview.Stop();
            _progressUpdateTimer?.Stop();
            _displayRecovery?.Dispose(); // unsubscribes from system display/power events and cancels pending recovery
            _displayRecovery = null;
            _projectorStatusTimer?.Stop();
            _displayPower?.Dispose();    // releases the keep-awake request so normal power management resumes
            _displayPower = null;

            // 3. Cancel Amen Resolve if pending or running
            _amenRequests.CancelAll();
            if (_amenTask != null)
            {
                _amenResolveService?.Cancel();
                try { await Task.WhenAny(_amenTask, Task.Delay(1000)); } catch { }
            }
            _amenResolveService?.Dispose();

            // 4. Stop Remote Control Server
            await _remoteControl.StopAsync(TimeSpan.FromSeconds(AppConstants.Timeouts.ShutdownTimeoutSeconds));

            // 5. Stop and dispose VLC resources
            if (_liveWindow != null)
            {
                _liveWindow.Stop();
                _liveWindow.Hide();
                _liveWindow.Dispose();
            }
            _libVLC?.Dispose();

            Log.Information("Shutdown cleanup finished.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during shutdown cleanup");
        }
        finally
        {
            Log.Information("Final process exit.");
            Application.Current.Shutdown();
        }
    }

    private void ApplySavedSidebarWidth()
    {
        try
        {
            var proportion = _settings.MainWindowLeftColumnProportion ?? 0.25;
            proportion = Math.Clamp(proportion, 0.05, 0.80);

            var pixelWidth = ActualWidth * proportion;

            var sidebarCol = RootGrid.ColumnDefinitions[0];
            pixelWidth = Math.Max(pixelWidth, sidebarCol.MinWidth);
            pixelWidth = Math.Min(pixelWidth, ActualWidth - 8 - 360);

            sidebarCol.Width = new GridLength(pixelWidth, GridUnitType.Pixel);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not restore sidebar width — using default");
        }
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        try
        {
            if (e.PreviousSize.Width <= 0 || ActualWidth <= 0) return;

            var sidebarCol = RootGrid.ColumnDefinitions[0];
            var currentProportion = sidebarCol.ActualWidth / e.PreviousSize.Width;
            var savedProportion   = _settings.MainWindowLeftColumnProportion ?? 0.25;

            if (Math.Abs(currentProportion - savedProportion) < 0.02)
            {
                var newPixelWidth = ActualWidth * savedProportion;
                newPixelWidth = Math.Max(newPixelWidth, sidebarCol.MinWidth);
                newPixelWidth = Math.Min(newPixelWidth, ActualWidth - 8 - 360);
                sidebarCol.Width = new GridLength(newPixelWidth, GridUnitType.Pixel);
            }
        }
        catch (Exception ex)
        {
            // Non-critical: the sidebar just keeps its current width.
            Log.Debug(ex, "Sidebar resize adjustment skipped");
        }
    }

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = MediaConstants.GetAllMediaFilter(),
            Multiselect = true
        };

        ConfigureDialogDirectory(dlg, preferPlaylistDir: false);

        if (dlg.ShowDialog() == true)
        {
            _settings.LastMediaDirectory = Path.GetDirectoryName(dlg.FileNames[0]);
            _settings.Save();
            await AddFilesCheckedAsync(dlg.FileNames, insertAt: null);
        }
    }

    /// <summary>
    /// Adds files after checking them off the UI thread, then reports how many were really added and why
    /// any were skipped. Shared by Add Files and drag-and-drop.
    /// </summary>
    private async Task AddFilesCheckedAsync(IReadOnlyList<string> files, int? insertAt)
    {
        FileCheckResult check;
        try
        {
            check = await PlaylistManager.CheckFilesAsync(files);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not check files to add");
            ShowStatus("The files could not be checked, so nothing was added.", isError: true);
            return;
        }

        // The list may have changed while the files were checked; AddCheckedFiles clamps the position.
        var start = insertAt is int i ? Math.Clamp(i, 0, _playlistManager.Items.Count) : _playlistManager.Items.Count;
        var added = _playlistManager.AddCheckedFiles(check.Accepted, _settings.DefaultServiceVolume, start);
        if (added > 0)
            PlaylistListBox.SelectedIndex = start + added - 1;
        ShowStatus(PlaylistManager.DescribeAdd(added, check.Skipped), isError: check.Skipped.Count > 0);
    }

    private async void ToggleDisplay_Click(object sender, RoutedEventArgs e)
    {
        if (EnsureVlcReady() == null) return;

        // If the window was closed by the user clicking X on it directly,
        // IsDisposed will be true even though _liveWindow is not null.
        // Recreate it rather than attempting Show() on a closed window.
        if (_liveWindow == null || _liveWindow.IsDisposed)
        {
            Log.Information("LiveOutputWindow is null or disposed, recreating it");
            _outputWanted = true;
            await RecreateLiveOutputWindowAsync();
            return;
        }

        if (_liveWindow.IsVisible)
        {
            // Hidden on purpose: stays hidden through disconnects and reconnects until shown again.
            _outputWanted = false;
            _displayRecovery?.CancelPending();
            HideOutputSafely();
            ReportProjector("Projector output hidden. It stays hidden until you show it again.", isError: false, force: true);
        }
        else
        {
            // Also the operator's way to retry when the output is hidden because the projector was missing.
            _outputWanted = true;
            _displayRecovery?.CancelPending();
            await ApplyProjectorOutputSafeAsync("show display", MonitorAsk.IfNeeded, forceStatus: true);
        }
    }

    /// <summary>Right-click menu on the Display button: let the operator pick the projector monitor again.</summary>
    private async void ChooseDisplayMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (EnsureVlcReady() == null) return;

        var monitors = _monitorService.GetMonitors();
        var operatorMonitor = _monitorService.GetMonitorForWindow(this, monitors);
        if (DisplaySelection.EligibleMonitors(monitors, operatorMonitor).Count == 0)
        {
            ShowStatus("Only one screen is connected, so there is nothing to choose.", isError: true);
            return;
        }

        _outputWanted = true;
        _displayRecovery?.CancelPending();

        if (_liveWindow == null || _liveWindow.IsDisposed)
        {
            await RecreateLiveOutputWindowAsync(MonitorAsk.Always);
            return;
        }

        await ApplyProjectorOutputSafeAsync("choose monitor", MonitorAsk.Always, forceStatus: true);
    }

    /// <summary>
    /// Right-click menu on the Display button: with only one screen, show the output in a small window on
    /// this screen for testing. Off at every start, so it can never be left on by accident for a service.
    /// </summary>
    private async void SingleScreenTest_Click(object sender, RoutedEventArgs e)
    {
        if (EnsureVlcReady() == null) return;

        _singleScreenTestMode = (sender as MenuItem)?.IsChecked ?? !_singleScreenTestMode;
        Log.Information("Single-screen test mode {State}", _singleScreenTestMode ? "on" : "off");

        if (_singleScreenTestMode)
            _outputWanted = true;

        if (_liveWindow == null || _liveWindow.IsDisposed)
        {
            await RecreateLiveOutputWindowAsync();
            return;
        }

        if (!_singleScreenTestMode && _singleScreenOutputActive)
            HideOutputSafely();

        await ApplyProjectorOutputSafeAsync("single-screen test toggled", MonitorAsk.Never, forceStatus: true);
    }

    private async Task RecreateLiveOutputWindowAsync(MonitorAsk ask = MonitorAsk.IfNeeded)
    {
        var old = _liveWindow;
        _liveWindow = null;
        if (old != null)
        {
            old.Dispose();
            try { old.Close(); } catch (InvalidOperationException) { /* already closed */ }
        }
        
        if (_libVLC == null) return; // PHASE 2: Safety guard

        _liveWindow = new LiveOutputWindow(_libVLC);
        _liveWindow.StateChanged += LiveWindow_StateChanged;
        _liveWindow.HiddenByUser += LiveWindow_HiddenByUser;

        if (!_liveWindow.IsPlayerAvailable)
        {
            // Images can still be shown; audio and video report a clear failure when played.
            Log.Error("Recreated output has no media player: {Reason}", _liveWindow.PlayerInitError);
            ShowStatus("The video and audio player could not be restarted. Images still work; restart ChurchDisplayApp to play audio or video.", isError: true);
        }
        
        if (ViewModel != null)
        {
            _liveWindow.MediaEnded += (s, e) => ViewModel.HandleMediaEnded();
            _liveWindow.MediaError += (s, e) =>
            {
                Log.Warning("Live output media error detected on recreated window. Forcing stop-state reconciliation.");
                ViewModel.HandleMediaError();
            };
            _mediaControlService?.UpdateLiveWindow(_liveWindow);
            _mediaControlService?.SetVolume(ViewModel.Volume);
            ViewModel.ReconcilePlaybackStopped("Live output window recreated");
        }
        
        _liveWindow.ShowBlank();
        await ApplyProjectorOutputSafeAsync("output window recreated", ask, forceStatus: true);
    }

    // ----- Projector placement (Phase 1–3). Decisions live in Services/DisplaySelection.cs. -----

    private enum MonitorAsk { Never, IfNeeded, Always }

    /// <summary>
    /// <see cref="ApplyProjectorOutputAsync"/> for fire-and-forget callers: never throws. If the output could not
    /// be placed, automatic recovery tries again: the window sometimes turns out not to be on the projector
    /// after placement (seen at startup on 2026-12-20 and 2026-12-23), and a second try works.
    /// </summary>
    private async Task ApplyProjectorOutputSafeAsync(string reason, MonitorAsk ask, bool forceStatus)
    {
        try
        {
            var outcome = await ApplyProjectorOutputAsync(reason, ask, forceStatus, CancellationToken.None);
            if (outcome == DisplayRecoveryOutcome.Failed && _outputWanted && !_isClosing)
                _displayRecovery?.NotifyDisplayChanged($"{reason} failed, trying again");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Projector output ({Reason}) failed", reason);
            HideOutputSafely();
            SetProjectorLink(ProjectorLink.Error);
            ReportProjector("Display error: the projector output is hidden so these controls stay usable.", isError: true, force: true);
        }
    }

    /// <summary>
    /// The one path that shows the projector output: finds the projector, moves the output there, verifies it,
    /// and only then sets Topmost. On any failure the output is hidden and the operator's controls stay usable.
    /// Media, playback position, volume and blanking are untouched.
    /// </summary>
    private async Task<DisplayRecoveryOutcome> ApplyProjectorOutputAsync(
        string reason, MonitorAsk ask, bool forceStatus, CancellationToken cancellationToken)
    {
        await _placementLock.WaitAsync(cancellationToken);
        try
        {
            return await ApplyProjectorOutputCoreAsync(reason, ask, forceStatus, cancellationToken);
        }
        finally
        {
            _placementLock.Release();
        }
    }

    private async Task<DisplayRecoveryOutcome> ApplyProjectorOutputCoreAsync(
        string reason, MonitorAsk ask, bool forceStatus, CancellationToken cancellationToken)
    {
        var window = _liveWindow;
        if (window == null || window.IsDisposed)
        {
            Log.Warning("Projector output ({Reason}): no live output window", reason);
            return DisplayRecoveryOutcome.Failed;
        }

        if (!_outputWanted)
        {
            HideOutputSafely();
            return DisplayRecoveryOutcome.HiddenByOperator;
        }

        var monitors = _monitorService.GetMonitors();
        var operatorMonitor = _monitorService.GetMonitorForWindow(this, monitors);
        var choice = DisplaySelection.Resolve(monitors, operatorMonitor, SavedProjector.From(_settings));
        Log.Information("Projector output ({Reason}): {Resolution}, projector {Projector}, controls on {Operator}",
            reason, choice.Resolution, choice.Monitor?.ToString() ?? "none", operatorMonitor?.ToString() ?? "unknown");

        var wantsAsk = ask == MonitorAsk.Always ||
            (ask == MonitorAsk.IfNeeded && choice.Resolution is ProjectorResolution.NeedsOperatorChoice
                or ProjectorResolution.ProjectorIsOperatorMonitor);

        if (wantsAsk && choice.Candidates.Count > 0)
        {
            var dialog = new MonitorSelectionWindow(monitors, operatorMonitor, choice.Monitor);
            if (IsLoaded)
                dialog.Owner = this;

            if (dialog.ShowDialog() == true && dialog.SelectedMonitor != null)
                SaveProjectorChoice(dialog.SelectedMonitor, monitors);
            else
                Log.Information("Projector selection cancelled; keeping the previous choice");

            // Screens may have changed while the dialog was open; resolve again from the saved choice.
            // After a cancel this keeps the previous valid projector, or none.
            monitors = _monitorService.GetMonitors();
            operatorMonitor = _monitorService.GetMonitorForWindow(this, monitors);
            choice = DisplaySelection.Resolve(monitors, operatorMonitor, SavedProjector.From(_settings));
        }
        else if (choice.Monitor != null && choice.ShouldSaveIdentity)
        {
            SaveProjectorChoice(choice.Monitor, monitors);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_outputWanted || window != _liveWindow || window.IsDisposed)
            return _outputWanted ? DisplayRecoveryOutcome.Failed : DisplayRecoveryOutcome.HiddenByOperator;

        var target = choice.Monitor;
        if (target == null)
        {
            if (_singleScreenTestMode)
                return ShowSingleScreenTestOutput(window, operatorMonitor);

            HideOutputSafely();
            var needsChoice = choice.Resolution is ProjectorResolution.NeedsOperatorChoice
                or ProjectorResolution.ProjectorIsOperatorMonitor;
            SetProjectorLink(needsChoice ? ProjectorLink.Error : ProjectorLink.Disconnected);
            ReportProjector(DisplaySelection.Describe(choice.Resolution),
                isError: choice.Resolution != ProjectorResolution.NoSecondaryMonitor, force: forceStatus);
            if (needsChoice)
                return DisplayRecoveryOutcome.NeedsOperatorChoice;

            // A projector saved by hardware ID cannot be checked while Windows reports no display IDs at all
            // (it often doesn't for a moment during an HDMI change). Report that so recovery keeps looking.
            var identitiesUnavailable = choice.Resolution == ProjectorResolution.SavedProjectorMissing
                && !string.IsNullOrEmpty(_settings.DisplayMonitorId)
                && monitors.Count > 0
                && monitors.All(m => string.IsNullOrEmpty(m.MonitorId));
            if (identitiesUnavailable)
                Log.Warning("Projector output ({Reason}): Windows reported no display identities; will check again", reason);
            return identitiesUnavailable ? DisplayRecoveryOutcome.IdentitiesUnavailable : DisplayRecoveryOutcome.ProjectorMissing;
        }

        // A real projector is available, so any single-screen test window gives way to it.
        _singleScreenOutputActive = false;
        window.Topmost = false;

        PlacementResult result = PlacementResult.Ok();
        if (!window.IsVisible)
        {
            // Move it while still hidden and verify its physical bounds before showing it, so it appears
            // straight on the projector (without taking focus) and never over these controls.
            result = _monitorService.PreMoveHiddenWindow(window, target, operatorMonitor);
            if (result.Success)
            {
                window.ShowActivated = false;
                window.Show();
            }
        }

        if (result.Success)
            result = _monitorService.PositionWindowOnMonitor(window, target, operatorMonitor, monitors);
        if (result.Success)
        {
            // Let WPF finish maximizing and laying out, then check again where the window really is.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            if (window != _liveWindow || window.IsDisposed)
                return DisplayRecoveryOutcome.Failed;
            if (!_outputWanted)
            {
                HideOutputSafely();
                return DisplayRecoveryOutcome.HiddenByOperator;
            }
            result = _monitorService.VerifyPlacement(window, target, operatorMonitor);
        }

        if (!result.Success)
        {
            HideOutputSafely();
            SetProjectorLink(ProjectorLink.Error);
            Log.Error("Projector output ({Reason}) failed placement on {Monitor}: {Message}", reason, target, result.Message);
            ReportProjector("Could not place the output on the projector, so it is hidden and these controls stay usable.",
                isError: true, force: forceStatus);
            return DisplayRecoveryOutcome.Failed;
        }

        window.Topmost = true;
        _projectorWidth = target.Width;
        _projectorHeight = target.Height;
        SetProjectorLink(ProjectorLink.Connected);
        Log.Information("Projector output ({Reason}) verified on {Monitor}", reason, target);
        ReportProjector($"Projector connected · {target.Width} × {target.Height}", isError: false, force: forceStatus);
        return DisplayRecoveryOutcome.Restored;
    }

    private void SaveProjectorChoice(MonitorService.MonitorBounds projector, IReadOnlyList<MonitorService.MonitorBounds> monitors)
    {
        _settings.DisplayMonitorId = projector.MonitorId;
        _settings.DisplayMonitorDeviceName = projector.DeviceName;
        // Kept up to date so an older version of the app still finds the projector.
        _settings.DisplayMonitorSide = DisplaySelection.LegacySide(projector, monitors);
        _settings.DisplayMonitorCount = monitors.Count;
        _settings.Save();
        Log.Information("Projector saved: {Monitor} (id {Id})", projector, projector.MonitorId ?? "unavailable");
    }

    /// <summary>Hides the output without touching media: playlist, position, volume and blanking are kept.</summary>
    private void HideOutputSafely()
    {
        var window = _liveWindow;
        _singleScreenOutputActive = false;
        if (window == null || window.IsDisposed) return;
        window.Topmost = false;
        if (window.IsVisible)
            window.Hide();
    }

    /// <summary>Single-screen test: a small, non-topmost window in the corner of this screen.</summary>
    private DisplayRecoveryOutcome ShowSingleScreenTestOutput(LiveOutputWindow window, MonitorService.MonitorBounds? operatorMonitor)
    {
        window.Topmost = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.WindowState = WindowState.Normal;
        window.Width = 640;
        window.Height = 360;

        // Bottom-right of this screen, placed in physical pixels. Converting a monitor edge to WPF Left/Top
        // with one DPI scale is wrong when the monitors use different scaling.
        if (operatorMonitor != null)
            _monitorService.PlaceInMonitorCorner(window, operatorMonitor, 640, 360, 24, 72);

        _singleScreenOutputActive = true;
        if (!window.IsVisible)
        {
            window.ShowActivated = false;
            window.Show();
            // Showing can re-apply WPF's own position; place it again now that it is visible.
            if (operatorMonitor != null)
                _monitorService.PlaceInMonitorCorner(window, operatorMonitor, 640, 360, 24, 72);
        }

        ReportProjector("Single-screen test: the output is in a small window on this screen.", isError: false, force: true);
        return DisplayRecoveryOutcome.Restored;
    }

    /// <summary>Shows projector status in the status area, skipping repeats of the same message unless forced.</summary>
    private void ReportProjector(string message, bool isError, bool force)
    {
        if (!force && message == _lastProjectorMessage)
            return;
        _lastProjectorMessage = message;
        ShowStatus(message, isError);
    }

    /// <summary>
    /// The output's size changed (F11 / Escape, or Windows). Once layout settles, make sure it has not ended up
    /// covering the operator's controls.
    /// </summary>
    private void LiveWindow_StateChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            var window = _liveWindow;
            if (window == null || window.IsDisposed || !window.IsVisible || !ReferenceEquals(sender, window))
                return;

            if (_singleScreenOutputActive)
            {
                if (window.WindowState == WindowState.Maximized)
                {
                    window.WindowState = WindowState.Normal;
                    ShowStatus("Single-screen test: the output stays in a small window so it cannot cover these controls.");
                }
                return;
            }

            // Placement changes the window state itself and verifies the result, so leave it alone meanwhile.
            if (_placementLock.CurrentCount == 0)
                return;

            ProtectOperatorScreen();

            // If that hid the output (say it was un-maximized or minimized off the projector), put it back:
            // no display change will arrive to trigger recovery on its own.
            if (_outputWanted && !window.IsVisible && ReferenceEquals(window, _liveWindow))
                _displayRecovery?.NotifyDisplayChanged("output window state changed");
        }));
    }

    /// <summary>
    /// <see cref="IDisplayRecoveryHost"/>: if the visible output is no longer safely on the projector, hide it
    /// at once. Cheap; does not restart media.
    /// </summary>
    public void ProtectOperatorScreen()
    {
        var window = _liveWindow;
        if (window == null || window.IsDisposed || !window.IsVisible || _singleScreenOutputActive)
            return;

        try
        {
            var monitors = _monitorService.GetMonitors();
            var operatorMonitor = _monitorService.GetMonitorForWindow(this, monitors);
            var choice = DisplaySelection.Resolve(monitors, operatorMonitor, SavedProjector.From(_settings));
            var rect = MonitorService.GetWindowPixelRect(window);

            var safe = choice.Monitor != null && rect != null &&
                DisplaySelection.IsPlacementAcceptable(rect.Value, choice.Monitor, operatorMonitor);
            if (safe)
                return;

            Log.Warning("Projector output is no longer safely on the projector ({Resolution}); hiding it", choice.Resolution);
            HideOutputSafely();
            SetProjectorLink(choice.Monitor == null ? ProjectorLink.Disconnected : ProjectorLink.Reconnecting);
            ReportProjector(choice.Monitor == null
                    ? "Projector disconnected. The output is hidden and will come back when the projector does."
                    : "Projector reconnecting…",
                isError: choice.Monitor == null, force: false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not check the projector output; hiding it to keep the controls usable");
            HideOutputSafely();
            SetProjectorLink(ProjectorLink.Error);
        }
    }

    /// <summary><see cref="IDisplayRecoveryHost"/>: restore the output the operator wants after a display change.</summary>
    public Task<DisplayRecoveryOutcome> RecoverAsync(CancellationToken cancellationToken)
    {
        if (_isClosing)
            return Task.FromResult(DisplayRecoveryOutcome.HiddenByOperator);
        return ApplyProjectorOutputAsync("display change", MonitorAsk.Never, forceStatus: false, cancellationToken);
    }

    // ----- Phase 4: manual projector reset -----

    private async void ResetProjector_Click(object sender, RoutedEventArgs e) => await ResetProjectorAsync();

    /// <summary>
    /// RESET PROJECTOR / Ctrl+Shift+R: cancel pending recovery, find the projector again and put the existing
    /// output back on it, through the same path as automatic recovery. The window is recreated only if it no
    /// longer exists. Playback, volume and blanking are not touched. Repeated presses never make a second window.
    /// </summary>
    private async Task ResetProjectorAsync()
    {
        if (EnsureVlcReady() == null) return;
        if (_resetInProgress)
        {
            Log.Information("Reset projector ignored: a reset is already running");
            return;
        }

        _resetInProgress = true;
        try
        {
            Log.Information("Reset projector requested (output {Wanted})", _outputWanted ? "wanted" : "hidden on purpose");
            _displayRecovery?.CancelPending();

            if (_liveWindow == null || _liveWindow.IsDisposed)
            {
                Log.Warning("Reset projector: the output window no longer exists; recreating it");
                await RecreateLiveOutputWindowAsync(MonitorAsk.Never);
                return;
            }

            if (!_outputWanted)
            {
                // Respect the intentional hide: check the projector is there, but do not show the output.
                var monitors = _monitorService.GetMonitors();
                var choice = DisplaySelection.Resolve(monitors, _monitorService.GetMonitorForWindow(this, monitors),
                    SavedProjector.From(_settings));
                ReportProjector(choice.Monitor != null
                        ? "Projector found. The output is still hidden; press SHOW / HIDE DISPLAY to show it."
                        : DisplaySelection.Describe(choice.Resolution),
                    isError: choice.Monitor == null, force: true);
                return;
            }

            SetProjectorLink(ProjectorLink.Reconnecting);
            ReportProjector("Resetting projector…", isError: false, force: true);

            if (_displayRecovery != null)
                await _displayRecovery.RecoverNowAsync("reset projector button");
            else
                await ApplyProjectorOutputSafeAsync("reset projector", MonitorAsk.Never, forceStatus: true);

            // Always confirm the result through the status area, even if it repeats the last message.
            RefreshProjectorStatus();
            var final = ProjectorDisplayState.Describe(_displayState.Status, _displayState.Width, _displayState.Height);
            // Single-screen test mode restoring its small window counts as a successful reset.
            var ok = _displayState.Status is ProjectorStatus.Connected or ProjectorStatus.Blanked
                or ProjectorStatus.TestWindow;
            ReportProjector(ok ? $"Reset complete: {final}" : $"Reset did not restore the projector. {_lastProjectorMessage}",
                isError: !ok, force: true);
        }
        finally
        {
            _resetInProgress = false;
        }
    }

    /// <summary>The operator pressed Alt+F4 on the projector window: treat it as an intentional hide.</summary>
    private void LiveWindow_HiddenByUser(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _liveWindow)) return;
        _outputWanted = false;
        _displayRecovery?.CancelPending();
        HideOutputSafely();
        ReportProjector("Projector output hidden. It stays hidden until you show it again.", isError: false, force: true);
        RefreshProjectorStatus();
    }

    // ----- Phase 5: projector status indicator -----

    private void SetProjectorLink(ProjectorLink link)
    {
        _projectorLink = link;
        RefreshProjectorStatus();
    }

    /// <summary>Recomputes the shared projector status from the window, the operator's intent and the link.</summary>
    private void RefreshProjectorStatus()
    {
        var window = _liveWindow;
        var windowUsable = window != null && !window.IsDisposed;
        var status = ProjectorDisplayState.Compute(
            outputWanted: _outputWanted,
            windowVisible: windowUsable && window!.IsVisible,
            showingContent: windowUsable && window!.IsShowingContent,
            singleScreenTest: _singleScreenOutputActive,
            link: _projectorLink);

        var connected = status is ProjectorStatus.Connected or ProjectorStatus.Blanked;
        _displayState.Update(status, connected ? _projectorWidth : null, connected ? _projectorHeight : null);

        // Phase 6: keep the display awake while the congregation can see the output, blanked included.
        _displayPower?.SetKeepAwake(_displayState.OutputOnProjector);
    }

    private void ApplyProjectorStatusToUi()
    {
        var status = _displayState.Status;
        ProjectorStatusText.Text = ProjectorDisplayState.Describe(status, _displayState.Width, _displayState.Height);
        ProjectorStatusDot.Fill = status switch
        {
            ProjectorStatus.Connected => Brushes.LimeGreen,
            ProjectorStatus.Blanked or ProjectorStatus.Reconnecting => Brushes.Gold,
            ProjectorStatus.Disconnected or ProjectorStatus.Error => Brushes.Red,
            _ => Brushes.Gray
        };
        ProjectorStatusPanel.ToolTip = status switch
        {
            ProjectorStatus.Connected => "The congregation sees the media.",
            ProjectorStatus.Blanked => "The congregation sees a black screen.",
            ProjectorStatus.Hidden => "The output is hidden. Press SHOW / HIDE DISPLAY to show it.",
            ProjectorStatus.Reconnecting => "Waiting for the projector. Press RESET PROJECTOR if this does not clear.",
            ProjectorStatus.Disconnected => "No projector output. Check the projector and its cable.",
            ProjectorStatus.Error => "The output could not be placed. Press RESET PROJECTOR, or right-click SHOW / HIDE DISPLAY to choose the projector.",
            ProjectorStatus.TestWindow => "Single-screen test: the output is in a small window on this screen.",
            _ => null
        };
    }

    private void CreatePlaylist_Click(object sender, RoutedEventArgs e)
    {
        var elementsWindow = new ServiceElementsWindow(_playlistManager, ConfirmDiscardOrSavePlaylist)
        {
            Owner = this
        };
        elementsWindow.ShowDialog();

        if (elementsWindow.AddedCount > 0)
        {
            _lastRemoved = null;
            ShowStatus($"Added {elementsWindow.AddedCount} item(s) to the playlist");
        }
    }

    // Drag and Drop Event Handlers for Playlist
    private void PlaylistListBox_DragOver(object sender, DragEventArgs e) => _playlistDragDropManager?.HandleListBoxDragOver(sender, e);
    private void PlaylistListBox_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) => _playlistDragDropManager?.HandleListBoxPreviewMouseLeftButtonDown(sender, e);
    private void PlaylistListBox_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e) => _playlistDragDropManager?.HandleListBoxPreviewMouseMove(sender, e);
    private void PlaylistListBox_Drop(object sender, DragEventArgs e) => _playlistDragDropManager?.HandleListBoxDrop(sender, e);

    private void PlaylistListBox_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.PlayCommand.Execute(null);
    }

    private void DeleteMenuItem_Click(object sender, RoutedEventArgs e) => RemoveSelectedItem();

    /// <summary>
    /// Removes the selected playlist item. No confirmation (Ctrl+Z brings it back), except for the item that
    /// is playing right now, because removing it stops the projection.
    /// </summary>
    private void RemoveSelectedItem()
    {
        if (PlaylistListBox.SelectedItem is not PlaylistItem item)
            return;

        var index = _playlistManager.Items.IndexOf(item);
        var isNowPlaying = ViewModel != null && ViewModel.NowPlayingIndex == index;

        if (isNowPlaying)
        {
            var answer = MessageBox.Show(
                $"'{item.FileName}' is playing now. Remove it and stop playback?",
                "Remove Playing Item",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
                return;
        }

        _playlistManager.RemoveItem(item);
        _lastRemoved = (item, index);

        if (_playlistManager.Items.Count > 0)
            PlaylistListBox.SelectedIndex = Math.Min(index, _playlistManager.Items.Count - 1);

        ShowStatus($"Removed '{item.FileName}'. Press Ctrl+Z to undo.");
    }

    private void UndoRemove()
    {
        if (_lastRemoved is not { } removed)
            return;

        _lastRemoved = null;
        var index = Math.Clamp(removed.Index, 0, _playlistManager.Items.Count);
        _playlistManager.Items.Insert(index, removed.Item);
        PlaylistListBox.SelectedItem = removed.Item;
        ShowStatus($"Restored '{removed.Item.FileName}'");
    }

    private void ProgressSlider_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ViewModel != null)
            ViewModel.IsScrubbing = true;
    }

    private async void ProgressSlider_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            if (_liveWindow != null && ProgressSlider.Maximum > 0)
            {
                double position = (ProgressSlider.Value / 100.0);
                _liveWindow.Seek(position);
                
                if (ViewModel != null && !ViewModel.IsPlaying)
                {
                    var info = _mediaControlService?.GetProgress();
                    if (info != null)
                    {
                        ViewModel.CurrentTimeStr = ViewModel.FormatTime(info.CurrentTime);
                    }
                }

                await Task.Delay(AppConstants.UI.LiveWindowSeekDelayMs);

                if (ViewModel != null && _liveWindow != null)
                {
                    ViewModel.IsScrubbing = false;
                    ViewModel.UpdateProgress();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during scrubbing slider release");
        }
        finally
        {
            if (ViewModel != null)
                ViewModel.IsScrubbing = false;
        }
    }

    // --- Amen Button Handler (Task C) ---

    private async void AmenButton_Click(object sender, RoutedEventArgs e)
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;

        // Capture the volume of what is playing now; Stop clears the now-playing item.
        float amenVolume = (float)vm.Volume;

        // Stop current media and clear all state. Stop also cancels any earlier Amen (pending or playing),
        // so two never overlap.
        vm.StopCommand.Execute(null);

        var service = _amenResolveService;
        if (service == null)
            return;

        // This request is superseded by the next Amen or by Play/Stop/Blank/Next/Previous from either interface.
        var request = _amenRequests.Begin();
        try
        {
            await Task.Delay(150, request); // let the stopped media release the audio device
        }
        catch (OperationCanceledException)
        {
            Log.Information("Pending Amen cancelled before it started");
            return;
        }

        _amenTask = Task.Run(async () =>
        {
            try
            {
                await service.ExecuteResolveAsync(amenVolume, request);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Amen resolve failed");
            }
        });
    }

    /// <summary>Cancels a pending Amen delay and silences an Amen that is playing.</summary>
    private void CancelAmen()
    {
        _amenRequests.CancelAll();
        _amenResolveService?.Cancel();
    }

    private void SavePlaylist_Click(object sender, RoutedEventArgs e) => SavePlaylistInteractive(forceSaveAs: false);

    private void SavePlaylistAs_Click(object sender, RoutedEventArgs e) => SavePlaylistInteractive(forceSaveAs: true);

    private void LoadPlaylist_Click(object sender, RoutedEventArgs e) => OpenPlaylistFromDialog();

    /// <summary>
    /// Saves the playlist. Saves straight to the current file when there is one, otherwise (or for Save As)
    /// asks where to save. Shows a short status message instead of a pop-up on success.
    /// </summary>
    /// <returns>True when the playlist was saved.</returns>
    private bool SavePlaylistInteractive(bool forceSaveAs)
    {
        if (_playlistManager.Items.Count == 0)
        {
            // Never write an empty list over a saved playlist; say what happened to the file.
            ShowStatus(_playlistManager.IsEditedEmptyPlaylist
                    ? $"The playlist is empty, so {_playlistManager.DisplayName} was not changed. Add items, or use Clear List to start a new playlist."
                    : "The playlist is empty. Add files before saving.",
                isError: true);
            return false;
        }

        var target = _playlistManager.CurrentFilePath;

        if (forceSaveAs || string.IsNullOrEmpty(target))
        {
            var dlg = new SaveFileDialog
            {
                Title = "Save Playlist",
                Filter = MediaConstants.GetPlaylistSaveFilter(),
                DefaultExt = MediaConstants.PlaylistExtension,
                AddExtension = true,
                OverwritePrompt = true
            };

            ConfigureDialogDirectory(dlg, preferPlaylistDir: true);

            if (!string.IsNullOrEmpty(target))
            {
                var currentDir = Path.GetDirectoryName(target);
                if (currentDir != null && Directory.Exists(currentDir))
                    dlg.InitialDirectory = currentDir;
                dlg.FileName = Path.GetFileNameWithoutExtension(target);
            }
            else
            {
                dlg.FileName = $"Service {DateTime.Now:yyyy-MM-dd}";
            }

            if (dlg.ShowDialog() != true)
                return false;

            target = dlg.FileName;
        }

        if (string.IsNullOrEmpty(target))
            return false;

        try
        {
            _playlistManager.SavePlaylist(target);
            _settings.LastPlaylistDirectory = Path.GetDirectoryName(target);
            _settings.Save();
            ShowStatus($"Saved {Path.GetFileName(target)}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not save playlist to {Path}", target);
            MessageBox.Show($"Error saving playlist: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void OpenPlaylistFromDialog()
    {
        if (!ConfirmDiscardOrSavePlaylist())
            return;

        var dlg = new OpenFileDialog
        {
            Title = "Open Playlist",
            Filter = MediaConstants.GetPlaylistOpenFilter()
        };

        ConfigureDialogDirectory(dlg, preferPlaylistDir: true);

        if (dlg.ShowDialog() == true)
            LoadPlaylistFile(dlg.FileName);
    }

    /// <summary>
    /// Opens a playlist the operator double-clicked in File Explorer (or chose with Open with).
    /// If the media engine is still starting, the file is opened as soon as it is ready.
    /// </summary>
    public void OpenPlaylistFromShell(string path)
    {
        if (_isClosing)
            return;

        // Still starting, or the crash-recovery offer is not answered yet: keep the request and open it after.
        if (!_vlcReady || !_startupRecoveryHandled)
        {
            _pendingShellPlaylist = path;
            return;
        }

        if (!FileProbe.Exists(path))
        {
            ShowStatus($"Could not find the playlist {Path.GetFileName(path)}.", isError: true);
            return;
        }

        if (!ConfirmDiscardOrSavePlaylist())
        {
            ShowStatus($"{Path.GetFileName(path)} was not opened, so your current playlist is unchanged. Open it from {path} when ready.",
                isError: true);
            return;
        }

        LoadPlaylistFile(path);
    }

    /// <summary>
    /// Opens a playlist without freezing the controls (a slow or offline network path cannot block Stop or
    /// Blank). A newer open, or Clear List, supersedes one still in progress; a failed open keeps the current list.
    /// </summary>
    private async void LoadPlaylistFile(string path)
    {
        var request = _playlistLoads.Begin();
        ShowStatus($"Opening {Path.GetFileName(path)}…");
        try
        {
            var problems = await _playlistManager.LoadPlaylistAsync(path, request);
            _lastRemoved = null;
            _settings.LastPlaylistDirectory = Path.GetDirectoryName(path);
            _settings.Save();

            var name = Path.GetFileName(path);
            var count = _playlistManager.Items.Count;
            if (problems.Count > 0)
            {
                ShowStatus(
                    $"Opened {name}: {count} item(s), {problems.Count} could not be found. Missing files are shown in red and stay in the playlist.",
                    isError: true);
            }
            else
            {
                ShowStatus($"Opened {name} ({count} item(s))");
            }
        }
        catch (OperationCanceledException)
        {
            Log.Information("Opening {Path} was superseded", path);
        }
        catch (PlaylistChangedDuringLoadException)
        {
            if (request.IsCancellationRequested)
                return;
            // The operator edited the list while the file was opening: nothing was replaced. Ask, and go through
            // the usual save prompt again if they still want the file.
            Log.Information("Opening {Path} stopped: the playlist was edited while it loaded", path);
            var answer = MessageBox.Show(this,
                $"You changed the playlist while {Path.GetFileName(path)} was opening, so your playlist was kept as it is.\n\n" +
                $"Open {Path.GetFileName(path)} now instead?",
                "Playlist Changed While Opening", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes && ConfirmDiscardOrSavePlaylist())
                LoadPlaylistFile(path);
            else
                ShowStatus($"{Path.GetFileName(path)} was not opened; your changes are kept.");
        }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested)
                return; // superseded; a newer request reports its own result
            Log.Warning(ex, "Could not open playlist {Path}", path);
            ShowStatus($"Could not open {Path.GetFileName(path)}; the current playlist is unchanged.", isError: true);
            MessageBox.Show($"Error opening playlist: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ClosePlaylist_Click(object sender, RoutedEventArgs e)
    {
        // Always a full reset, even when the list is already empty: a saved playlist emptied item by item
        // still remembers its file, and the next Save would otherwise overwrite that file.
        if (!ConfirmDiscardOrSavePlaylist())
            return;

        _playlistLoads.CancelAll(); // an open still in progress must not refill the list afterwards

        ViewModel?.StopCommand.Execute(null);
        _playlistManager.Clear();
        _lastRemoved = null;
        PlaylistListBox.SelectedIndex = -1;
    }

    /// <returns>False when the operator cancelled the action.</returns>
    private bool ConfirmDiscardOrSavePlaylist()
    {
        // Nothing to lose when the list is empty or unchanged.
        if (!_playlistManager.IsDirty || _playlistManager.Items.Count == 0)
            return true;

        var name = _playlistManager.DisplayName ?? "The current playlist";
        var result = MessageBox.Show(
            $"'{name}' has unsaved changes.\n\nWould you like to save before continuing?",
            "Save Playlist?",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Cancel)
            return false;

        if (result != MessageBoxResult.Yes)
            return true;

        return SavePlaylistInteractive(forceSaveAs: false);
    }

    /// <summary>
    /// Offers to restore the playlist that was open when the app last closed unexpectedly.
    /// </summary>
    private void OfferPlaylistRecovery()
    {
        if (_isClosing || !_playlistManager.RecoveryUnresolved || _playlistManager.Items.Count > 0)
            return;

        var answer = MessageBox.Show(
            this,
            "The app closed unexpectedly last time with an unsaved playlist.\n\nWould you like to restore it?",
            "Restore Playlist?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            var kept = _playlistManager.DeclineRecovery();
            ShowStatus(kept != null
                ? $"Unsaved playlist not restored. A copy is kept at {kept} in case you need it."
                : "Unsaved playlist not restored.");
            return;
        }

        var result = _playlistManager.TryRestoreRecovery();
        var folder = Path.GetDirectoryName(_playlistManager.RecoveryPath);
        switch (result.Status)
        {
            case RecoveryRestoreStatus.Restored:
                ShowStatus($"Restored your unsaved playlist ({_playlistManager.Items.Count} item(s)). Press Ctrl+S to save it.");
                break;

            case RecoveryRestoreStatus.RestoredFromBackup:
                ShowStatus($"Restored your unsaved playlist from its backup copy ({_playlistManager.Items.Count} item(s)). " +
                    "The newest copy was damaged and has been kept. Press Ctrl+S to save.", isError: true);
                break;

            case RecoveryRestoreStatus.Damaged:
                MessageBox.Show(this,
                    "The unsaved playlist could not be restored because its recovery files are damaged.\n\n" +
                    $"Nothing was deleted: the files were kept in\n{folder}\nas:\n" +
                    string.Join("\n", result.PreservedCopies.Select(Path.GetFileName)) +
                    $"\n\nDetails: {result.Error}",
                    "Restore Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
                break;

            case RecoveryRestoreStatus.Unreadable:
                MessageBox.Show(this,
                    "The unsaved playlist could not be read right now" +
                    (result.Error != null ? $" ({result.Error})" : "") + ".\n\n" +
                    "It has been kept and will be offered again the next time the app starts. Until then, " +
                    "save your work with Ctrl+S: automatic crash snapshots are paused so they cannot overwrite it.",
                    "Restore Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
                break;

            case RecoveryRestoreStatus.NotFound:
                ShowStatus("The unsaved playlist is no longer there, so there was nothing to restore.", isError: true);
                break;
        }
    }

    /// <summary>Shows the playlist name (and a dot when it has unsaved changes) in the title bar and sidebar header.</summary>
    private void UpdatePlaylistTitle()
    {
        var name = _playlistManager.DisplayName;
        var dirtyMark = _playlistManager.IsDirty ? " •" : string.Empty;

        Title = name == null ? BaseTitle : $"{name}{dirtyMark} — {BaseTitle}";
        PlaylistNameText.Text = name == null ? "📂 PLAYLIST" : $"📂 {name}{dirtyMark}";
    }

    /// <summary>Shows a short message under the playlist buttons that disappears by itself.</summary>
    internal void ShowStatus(string message, bool isError = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = isError ? Brushes.Firebrick : Brushes.DarkGreen;
        StatusText.Visibility = Visibility.Visible;

        _statusTimer ??= new DispatcherTimer();
        _statusTimer.Stop();
        _statusTimer.Interval = TimeSpan.FromSeconds(isError ? 10 : 5);
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
    }

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        StatusText.Text = string.Empty;
        StatusText.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Handles the operator shortcuts at window level so they work whichever control has focus
    /// (a focused button or slider would otherwise swallow Space and the arrow keys).
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (e.Handled || Keyboard.FocusedElement is TextBox)
            return;

        // A held key auto-repeats; during a service that would skip several songs or toggle play/pause rapidly.
        if (e.IsRepeat)
        {
            if (e.Key is Key.Space or Key.Left or Key.Right or Key.B or Key.Delete)
                e.Handled = true;
            return;
        }

        var modifiers = Keyboard.Modifiers;

        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.S: SavePlaylistInteractive(forceSaveAs: false); e.Handled = true; break;
                case Key.O: OpenPlaylistFromDialog(); e.Handled = true; break;
                case Key.Z: UndoRemove(); e.Handled = true; break;
            }
            return;
        }

        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.S)
            {
                SavePlaylistInteractive(forceSaveAs: true);
                e.Handled = true;
            }
            else if (e.Key == Key.R)
            {
                _ = ResetProjectorAsync();
                e.Handled = true;
            }
            return;
        }

        if (modifiers != ModifierKeys.None)
            return;

        var vm = _vlcReady ? ViewModel : null;

        switch (e.Key)
        {
            case Key.Space: vm?.TogglePlayPauseCommand.Execute(null); e.Handled = true; break;
            case Key.Right: vm?.NextCommand.Execute(null); e.Handled = true; break;
            case Key.Left: vm?.PreviousCommand.Execute(null); e.Handled = true; break;
            case Key.B: vm?.BlankCommand.Execute(null); e.Handled = true; break;
            case Key.F11: vm?.ToggleFullscreenCommand.Execute(null); e.Handled = true; break;
            case Key.Escape: vm?.ExitFullscreenCommand.Execute(null); e.Handled = true; break;
            case Key.Delete:
                if (PlaylistListBox.IsKeyboardFocusWithin)
                {
                    RemoveSelectedItem();
                    e.Handled = true;
                }
                break;
        }
    }

    #region IDisplayController Implementation

    public void Next()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.NextCommand.Execute(null);
    }
    public void Previous()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.PreviousCommand.Execute(null);
    }
    public RemotePlayOutcome Play()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return new RemotePlayOutcome(RemotePlayResult.NotReady);
        return vm.PlayFromRemote(out var failure)
            ? RemotePlayOutcome.Started
            : new RemotePlayOutcome(RemotePlayResult.Failed, failure);
    }
    public void Pause()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.PauseCommand.Execute(null);
    }
    public void Stop()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.StopCommand.Execute(null);
    }
    public void Blank()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.BlankCommand.Execute(null);
    }
    public void SetVolume(double volume)
    {
        var vm = EnsureVlcReady();
        if (vm == null || !double.IsFinite(volume)) return;
        var clamped = Math.Clamp(volume, 0.0, 1.0);
        Log.Debug("IDisplayController.SetVolume called with {Volume:P0} (clamped to {Clamped:P0})", volume, clamped);
        vm.Volume = clamped;
    }
    public void VolumeUp()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.Volume = Math.Clamp(vm.Volume + 0.02, 0.0, 1.0);
    }
    public void VolumeDown()
    {
        var vm = EnsureVlcReady();
        if (vm == null) return;
        vm.Volume = Math.Clamp(vm.Volume - 0.02, 0.0, 1.0);
    }
    public RemotePlayOutcome PlayIndex(int index, int? expectedPlaylistVersion = null)
    {
        var vm = EnsureVlcReady();
        if (vm == null) return new RemotePlayOutcome(RemotePlayResult.NotReady);

        // The remote's list is out of date: the operator added, removed, or reordered items since it loaded.
        if (expectedPlaylistVersion is int expected && expected != _playlistManager.Version)
        {
            Log.Information("Remote play of index {Index} rejected: playlist version {Expected} is stale (now {Current})",
                index, expected, _playlistManager.Version);
            return new RemotePlayOutcome(RemotePlayResult.StalePlaylist);
        }

        if (index < 0 || index >= _playlistManager.Items.Count)
            return new RemotePlayOutcome(RemotePlayResult.NotFound);

        var item = _playlistManager.Items[index];

        // Checked before touching the selection or playback: what is on screen now keeps playing, and the
        // operator gets a status message instead of a dialog box that would block the controls.
        if (!FileProbe.Exists(item.FullPath))
        {
            item.IsMissing = true;
            var message = $"'{item.FileName}' is missing or its drive is disconnected.";
            Log.Warning("Remote play of {File} refused: file missing", item.FullPath);
            ShowStatus($"Phone remote: {message}", isError: true);
            return new RemotePlayOutcome(RemotePlayResult.FileMissing, message);
        }

        vm.SelectedItem = item;
        return vm.PlayFromRemote(out var failure)
            ? RemotePlayOutcome.Started
            : new RemotePlayOutcome(RemotePlayResult.Failed, failure);
    }

    public void Amen()
    {
        // Already on the UI thread (the remote server dispatches here).
        if (EnsureVlcReady() == null) return;
        AmenButton_Click(this, new RoutedEventArgs());
    }

    public RemoteStatus GetStatus()
    {
        if (ViewModel != null && _mediaControlService != null)
        {
            var progress = _mediaControlService.GetProgress();

            return new RemoteStatus(
                ViewModel.CurrentMediaTitle,
                progress?.ProgressPercent ?? 0,
                progress != null ? ViewModel.FormatTime(progress.CurrentTime) : "00:00",
                progress != null ? ViewModel.FormatTime(progress.Duration) : "00:00",
                ViewModel.Volume,
                ViewModel.NowPlayingIndex,
                ViewModel.IsPlaying,
                ViewModel.IsBlanked,
                _playlistManager.Version
            );
        }

        return new RemoteStatus("Loading...", 0, "00:00", "00:00", 0.5, PlaylistVersion: _playlistManager.Version);
    }

    public RemotePlaylist GetPlaylist()
    {
        var items = _playlistManager.Items
            .Select((item, i) => new RemotePlaylistItem(i, item.FileName))
            .ToList();
        return new RemotePlaylist(_playlistManager.Version, items);
    }

    /// <summary>
    /// Guards VLC-dependent actions. Returns the ViewModel if VLC is ready,
    /// or null if VLC is still initializing or failed to initialize.
    /// Callers should check for null and return early.
    /// </summary>
    private MainViewModel? EnsureVlcReady()
    {
        if (_vlcReady && ViewModel != null)
            return ViewModel;

        if (_vlcInitFailed)
        {
            Log.Warning("VLC action blocked: media engine initialization failed.");
        }
        else
        {
            Log.Information("VLC action blocked: media engine still initializing.");
        }
        return null;
    }

    #endregion

    #region Media Pulse Animation

    private void StartMediaPulseAnimation()
    {
        if (_mediaPulseTimer != null) return;

        _mediaPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _mediaPulseTimer.Tick += (s, e) =>
        {
            _mediaPulseOpacity += _mediaPulseDirection * 0.02;
            if (_mediaPulseOpacity >= 1.0) { _mediaPulseOpacity = 1.0; _mediaPulseDirection = -1; }
            else if (_mediaPulseOpacity <= 0.3) { _mediaPulseOpacity = 0.3; _mediaPulseDirection = 1; }

            _mediaPulseBrush.Opacity = _mediaPulseOpacity;
            MediaControlsContainer.Background = _mediaPulseBrush;
        };
        _mediaPulseTimer.Start();
    }

    private void StopMediaPulseAnimation()
    {
        if (_mediaPulseTimer != null)
        {
            _mediaPulseTimer.Stop();
            _mediaPulseTimer = null;
        }
        _mediaPulseOpacity = 0.3;
        _mediaPulseDirection = 1;
        MediaControlsContainer.Background = Brushes.White;
    }

    #endregion
}
