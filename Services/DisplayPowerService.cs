using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Serilog;

namespace ChurchDisplayApp.Services;

/// <summary>
/// Keeps the display and system awake while the projector output is on, using SetThreadExecutionState.
/// The request belongs to the thread that made it, so one dedicated thread makes and releases every request.
/// Nothing is written to Windows power settings; the request ends when released or when the app exits.
/// An explicit Sleep, Shut down or lid close by the user is not blocked by this request.
/// </summary>
public sealed class DisplayPowerService : IDisposable
{
    public const uint ES_SYSTEM_REQUIRED = 0x00000001;
    public const uint ES_DISPLAY_REQUIRED = 0x00000002;
    public const uint ES_CONTINUOUS = 0x80000000;

    public const uint KeepAwakeFlags = ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED;
    public const uint ReleaseFlags = ES_CONTINUOUS;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private readonly Func<uint, uint> _setState;
    private readonly BlockingCollection<bool> _requests = new();
    private readonly Thread _thread;
    private bool _wanted; // last value queued, touched only by callers of SetKeepAwake
    private readonly object _gate = new();
    private bool _disposed;

    /// <param name="setState">The native call; replaced in tests. Returns 0 on failure.</param>
    public DisplayPowerService(Func<uint, uint>? setState = null)
    {
        _setState = setState ?? SetThreadExecutionState;
        _thread = new Thread(Run) { IsBackground = true, Name = "DisplayPower" };
        _thread.Start();
    }

    /// <summary>Whether the keep-awake request is currently held (as last applied on the power thread).</summary>
    public bool IsKeepingAwake { get; private set; }

    /// <summary>Managed id of the thread that makes the requests (for tests).</summary>
    public int ThreadId => _thread.ManagedThreadId;

    /// <summary>Requests or releases keep-awake. Cheap to call often: only changes are sent to Windows.</summary>
    public void SetKeepAwake(bool keepAwake)
    {
        lock (_gate)
        {
            if (_disposed || keepAwake == _wanted)
                return;
            _wanted = keepAwake;
            _requests.Add(keepAwake);
        }
    }

    private void Run()
    {
        foreach (var keepAwake in _requests.GetConsumingEnumerable())
            Apply(keepAwake);

        // Shutting down: always leave normal power management in place.
        if (IsKeepingAwake)
            Apply(false);
    }

    private void Apply(bool keepAwake)
    {
        try
        {
            var previous = _setState(keepAwake ? KeepAwakeFlags : ReleaseFlags);
            if (previous == 0)
            {
                Log.Warning("SetThreadExecutionState({Mode}) failed (error {Error})",
                    keepAwake ? "keep awake" : "release", Marshal.GetLastWin32Error());
                ForgetFailedRequest(keepAwake);
                return;
            }

            IsKeepingAwake = keepAwake;
            Log.Information(keepAwake
                ? "Display sleep blocked while the projector output is on"
                : "Display sleep allowed again");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SetThreadExecutionState call failed");
            ForgetFailedRequest(keepAwake);
        }
    }

    /// <summary>
    /// A request did not take effect: point <c>_wanted</c> back at the state Windows actually has, so the next
    /// SetKeepAwake call (the status timer calls it every 500ms) queues the request again.
    /// Leaves it alone if a newer request has already changed what is wanted.
    /// </summary>
    private void ForgetFailedRequest(bool keepAwake)
    {
        lock (_gate)
        {
            if (_wanted == keepAwake)
                _wanted = IsKeepingAwake;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _requests.CompleteAdding();
        }

        // The release runs on the power thread; wait briefly so it happens before the process ends.
        if (!_thread.Join(TimeSpan.FromSeconds(2)))
            Log.Warning("Display power thread did not finish in time");
        _requests.Dispose();
    }
}
