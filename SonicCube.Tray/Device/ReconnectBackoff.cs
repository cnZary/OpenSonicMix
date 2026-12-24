namespace SonicCube.Tray.Device;

/// <summary>
/// 自动重连退避:设备在线但打不开(如端口被其他程序占用)时,连续失败的等待按 2→4→8→16→30 秒递增。
/// 时间由调用方传入(单调毫秒),仅供监控循环单线程使用。
/// </summary>
internal sealed class ReconnectBackoff
{
    private const long InitialDelayMs = 2_000;
    private const long MaxDelayMs = 30_000;

    private long _delayMs;
    private long _nextAttemptAt;

    public bool CanAttempt(long nowMs) => _delayMs == 0 || nowMs >= _nextAttemptAt;

    /// <summary>记录一次失败,返回距下次允许尝试的毫秒数。</summary>
    public long RecordFailure(long nowMs)
    {
        _delayMs = _delayMs == 0 ? InitialDelayMs : Math.Min(_delayMs * 2, MaxDelayMs);
        _nextAttemptAt = nowMs + _delayMs;
        return _delayMs;
    }

    /// <summary>已连接或设备已拔出:下次发现设备时立即尝试。</summary>
    public void Reset() => _delayMs = 0;
}
