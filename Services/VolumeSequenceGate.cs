namespace ChurchDisplayApp.Services;

/// <summary>
/// Keeps remote volume changes in the order the operator made them. Each phone numbers its volume requests;
/// a request that arrives after a newer one from the same phone (slow Wi-Fi, a retry after a timeout) is
/// dropped, so the last intended volume always wins. Requests without a number are always applied (older
/// remote pages, curl).
/// </summary>
public sealed class VolumeSequenceGate
{
    private const int MaxClients = 64;
    private readonly object _lock = new();
    private readonly Dictionary<string, long> _lastByClient = new(StringComparer.Ordinal);
    private readonly Queue<string> _clientOrder = new();

    /// <returns>True to apply the request; false when it is older than one already applied.</returns>
    public bool TryAccept(string? clientId, long? sequence)
    {
        if (string.IsNullOrEmpty(clientId) || sequence is not long seq)
            return true;

        lock (_lock)
        {
            if (_lastByClient.TryGetValue(clientId, out var last))
            {
                if (seq <= last)
                    return false;
                _lastByClient[clientId] = seq;
                return true;
            }

            // A phone reloading the page starts again from 1 under a new id, so ids are not reused.
            _lastByClient[clientId] = seq;
            _clientOrder.Enqueue(clientId);
            while (_clientOrder.Count > MaxClients)
                _lastByClient.Remove(_clientOrder.Dequeue());
            return true;
        }
    }
}
