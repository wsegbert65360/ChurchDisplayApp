using Microsoft.Win32;
using Serilog;

namespace ChurchDisplayApp.Services;

/// <summary>What one recovery attempt achieved.</summary>
public enum DisplayRecoveryOutcome
{
    /// <summary>The output is on the projector (or was already correct).</summary>
    Restored,
    /// <summary>The operator hid the output on purpose; nothing to restore.</summary>
    HiddenByOperator,
    /// <summary>The saved projector is not connected yet.</summary>
    ProjectorMissing,
    /// <summary>The operator must pick a projector; automatic recovery will not guess.</summary>
    NeedsOperatorChoice,
    /// <summary>The projector is there but the output could not be placed on it.</summary>
    Failed,
    /// <summary>
    /// A projector is saved by hardware ID, but Windows reported no display IDs at all, so it cannot be checked.
    /// Usually brief during an HDMI change; recovery keeps checking instead of giving up after the retries.
    /// </summary>
    IdentitiesUnavailable
}

/// <summary>The window-side half of recovery. All calls arrive on the UI thread.</summary>
public interface IDisplayRecoveryHost
{
    /// <summary>
    /// Fast check run as soon as a display change is reported: if the visible output is no longer safely on
    /// the projector, hide it and drop Topmost so the operator keeps their controls. Must not restart media.
    /// </summary>
    void ProtectOperatorScreen();

    /// <summary>Re-detects monitors, resolves the saved projector and restores the output the operator wants.</summary>
    Task<DisplayRecoveryOutcome> RecoverAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Watches for display and power changes and brings the projector output back without an app restart.
/// Windows sends several notifications during one HDMI change, so recovery waits until they stop,
/// then retries a few times if the projector is slow to appear.
/// </summary>
public sealed class DisplayRecoveryService : IDisposable
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(1.5);
    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
        new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) };

    /// <summary>
    /// Extra attempts, at the last retry delay, while Windows reports no display IDs (about 5 minutes by default).
    /// </summary>
    public const int DefaultIdentityRetries = 30;

    private readonly IDisplayRecoveryHost _host;
    private readonly Func<Func<Task>, Task> _runOnUi;
    private readonly TimeSpan _debounce;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly int _identityRetries;
    private readonly bool _subscribed;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _recoveryLock = new(1, 1);
    private CancellationTokenSource? _pending;
    private bool _disposed;

    /// <param name="host">The window that owns the output.</param>
    /// <param name="runOnUi">Runs a callback on the UI thread (Dispatcher.InvokeAsync in the app; inline in tests).</param>
    /// <param name="debounce">Quiet period after the last notification before recovering.</param>
    /// <param name="retryDelays">Waits between unsuccessful attempts. After the last one, recovery waits for the next event.</param>
    /// <param name="subscribeToSystemEvents">False in tests.</param>
    /// <param name="identityRetries">
    /// Extra attempts after the retries while the outcome is <see cref="DisplayRecoveryOutcome.IdentitiesUnavailable"/>.
    /// </param>
    public DisplayRecoveryService(
        IDisplayRecoveryHost host,
        Func<Func<Task>, Task> runOnUi,
        TimeSpan? debounce = null,
        IReadOnlyList<TimeSpan>? retryDelays = null,
        bool subscribeToSystemEvents = true,
        int identityRetries = DefaultIdentityRetries)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _runOnUi = runOnUi ?? throw new ArgumentNullException(nameof(runOnUi));
        _debounce = debounce ?? DefaultDebounce;
        _retryDelays = retryDelays ?? DefaultRetryDelays;
        _identityRetries = Math.Max(0, identityRetries);

        if (subscribeToSystemEvents)
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _subscribed = true;
        }
    }

    /// <summary>Number of recovery attempts started (for tests and logs).</summary>
    public int AttemptCount { get; private set; }

    /// <summary>The most recent background recovery run (for tests).</summary>
    public Task LastRun { get; private set; } = Task.CompletedTask;

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => NotifyDisplayChanged("display settings changed");

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            NotifyDisplayChanged("system resumed");
    }

    /// <summary>
    /// Reports a display change. Safe from any thread. Protects the operator's screen at once, then recovers
    /// after the notifications stop. A newer notification cancels the pending wait and any scheduled retries.
    /// </summary>
    public void NotifyDisplayChanged(string reason)
    {
        var token = StartNewRun();
        if (token == null) return;

        Log.Information("Display change: {Reason}", reason);
        LastRun = RunAsync(reason, token.Value, debounce: true);
    }

    /// <summary>
    /// Cancels pending work and recovers now, without the debounce. For a manual reset by the operator.
    /// </summary>
    public Task RecoverNowAsync(string reason)
    {
        var token = StartNewRun();
        if (token == null) return Task.CompletedTask;

        Log.Information("Immediate display recovery: {Reason}", reason);
        LastRun = RunAsync(reason, token.Value, debounce: false);
        return LastRun;
    }

    /// <summary>Cancels any pending wait or retry without starting new work.</summary>
    public void CancelPending()
    {
        lock (_gate)
        {
            // Cancel only. The superseded run may still be waiting on this token, and disposing it under a
            // waiter throws ObjectDisposedException. A plain CancellationTokenSource needs no disposal.
            _pending?.Cancel();
            _pending = null;
        }
    }

    private CancellationToken? StartNewRun()
    {
        lock (_gate)
        {
            if (_disposed) return null;
            _pending?.Cancel(); // not disposed: see CancelPending
            _pending = new CancellationTokenSource();
            return _pending.Token;
        }
    }

    private async Task RunAsync(string reason, CancellationToken token, bool debounce)
    {
        try
        {
            // Protect the operator straight away: a projector that just vanished may have left the output
            // maximized on the operator's screen.
            await _runOnUi(() =>
            {
                if (!token.IsCancellationRequested)
                    _host.ProtectOperatorScreen();
                return Task.CompletedTask;
            });

            if (debounce)
                await Task.Delay(_debounce, token);

            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();

                var outcome = DisplayRecoveryOutcome.Failed;
                // Only one recovery touches the window at a time. A newer run waits here, then proceeds.
                await _recoveryLock.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    AttemptCount++;
                    await _runOnUi(async () => outcome = await _host.RecoverAsync(token));
                }
                finally
                {
                    _recoveryLock.Release();
                }

                Log.Information("Display recovery ({Reason}) attempt {Attempt}: {Outcome}", reason, attempt + 1, outcome);

                if (outcome is DisplayRecoveryOutcome.Restored or DisplayRecoveryOutcome.HiddenByOperator
                    or DisplayRecoveryOutcome.NeedsOperatorChoice)
                    return;

                // A manual reset waits for this run, and the button is locked meanwhile. Do not hold it for the long
                // identity checks: finish now and carry on in the background.
                if (!debounce && _identityRetries > 0 && attempt >= _retryDelays.Count
                    && outcome == DisplayRecoveryOutcome.IdentitiesUnavailable)
                {
                    token.ThrowIfCancellationRequested();
                    NotifyDisplayChanged($"{reason}, still checking");
                    return;
                }

                // While Windows reports no display IDs the saved projector cannot be checked at all, so keep
                // looking (at the slowest retry pace) for a while instead of waiting for an event that may
                // already have passed.
                var limit = _retryDelays.Count
                    + (outcome == DisplayRecoveryOutcome.IdentitiesUnavailable ? _identityRetries : 0);
                if (attempt >= limit || _retryDelays.Count == 0)
                {
                    Log.Information("Display recovery gave up after {Attempts} attempts; waiting for the next display change", attempt + 1);
                    return;
                }

                await Task.Delay(_retryDelays[Math.Min(attempt, _retryDelays.Count - 1)], token);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer display change, a manual reset, or shutdown.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Display recovery failed ({Reason})", reason);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pending?.Cancel(); // not disposed: an in-flight run may still be waiting on it
            _pending = null;
        }

        if (_subscribed)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
    }
}
