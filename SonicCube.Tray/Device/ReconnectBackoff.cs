namespace SonicCube.Tray.Device;

/// <summary>
/// Backoff for automatic reconnects when the device is present but cannot be opened (for example,
/// another program holds the port). Consecutive failures wait 2, 4, 8, 16, then 30 seconds.
/// Callers pass monotonic milliseconds. Not thread-safe; each reconnect loop has its own.
/// </summary>
internal sealed class ReconnectBackoff
{
    private const long InitialDelayMs = 2_000;
    private const long MaxDelayMs = 30_000;

    private long _delayMs;
    private long _nextAttemptAt;

    public bool CanAttempt(long nowMs) => _delayMs == 0 || nowMs >= _nextAttemptAt;

    /// <summary>Records a failure and returns the milliseconds until the next allowed attempt.</summary>
    public long RecordFailure(long nowMs)
    {
        _delayMs = _delayMs == 0 ? InitialDelayMs : Math.Min(_delayMs * 2, MaxDelayMs);
        _nextAttemptAt = nowMs + _delayMs;
        return _delayMs;
    }

    /// <summary>Call when connected or unplugged, so the next detection is tried immediately.</summary>
    public void Reset() => _delayMs = 0;
}
