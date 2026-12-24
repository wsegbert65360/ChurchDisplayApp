namespace ChurchDisplayApp.Services;

/// <summary>
/// Hands out a cancellation token per request, where starting a new request or cancelling cancels every
/// earlier one. Used for the Amen resolve so a pending delay or a playing chord is dropped as soon as the
/// operator does something else, from the desktop or the remote.
/// </summary>
public sealed class SupersedingRequestGate
{
    private readonly object _lock = new();
    private CancellationTokenSource? _current;

    /// <summary>Cancels any earlier request and returns the token for a new one.</summary>
    public CancellationToken Begin()
    {
        lock (_lock)
        {
            _current?.Cancel();
            // Not disposed: tokens handed out earlier may still be observed or registered by their owners.
            _current = new CancellationTokenSource();
            return _current.Token;
        }
    }

    /// <summary>Cancels the current request, if any.</summary>
    public void CancelAll()
    {
        lock (_lock)
        {
            _current?.Cancel();
            _current = null;
        }
    }
}
