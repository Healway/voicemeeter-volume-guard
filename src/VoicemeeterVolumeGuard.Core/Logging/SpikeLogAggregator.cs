namespace VoicemeeterVolumeGuard.Core.Logging;

/// <summary>
/// Aggregates identical repeated spike-blocked warning messages within a fixed time window
/// so persistent 5-second spikes do not flood guard.log with thousands of duplicate lines.
/// Not thread-safe; intended to be owned by the single GuardEngine worker thread.
/// </summary>
public sealed class SpikeLogAggregator
{
    private readonly long _windowMs;
    private string? _activeKey;
    private string? _activeMessage;
    private long _windowStartTickMs;
    private int _suppressedCount;

    public SpikeLogAggregator(int windowSeconds = 60)
    {
        _windowMs = Math.Max(5, windowSeconds) * 1000L;
    }

    public (string? SummaryToEmitFirst, string? MessageToEmit) Record(string key, string message, long nowTickMs)
    {
        if (_activeKey is null)
        {
            _activeKey = key;
            _activeMessage = message;
            _windowStartTickMs = nowTickMs;
            _suppressedCount = 0;
            return (null, message);
        }

        var sameKey = string.Equals(_activeKey, key, StringComparison.Ordinal);
        var elapsedMs = Math.Max(0, nowTickMs - _windowStartTickMs);

        if (sameKey && elapsedMs < _windowMs)
        {
            _suppressedCount++;
            _activeMessage = message;
            return (null, null);
        }

        var summary = BuildSummaryIfAny(nowTickMs);
        _activeKey = key;
        _activeMessage = message;
        _windowStartTickMs = nowTickMs;
        _suppressedCount = 0;
        return (summary, message);
    }

    public string? FlushIfDue(long nowTickMs, bool force = false)
    {
        if (_activeKey is null || _suppressedCount <= 0)
        {
            if (force && _activeKey is not null && nowTickMs - _windowStartTickMs >= _windowMs)
            {
                _activeKey = null;
                _activeMessage = null;
            }
            return null;
        }

        if (!force && nowTickMs - _windowStartTickMs < _windowMs)
        {
            return null;
        }

        var summary = BuildSummaryIfAny(nowTickMs);
        _activeKey = null;
        _activeMessage = null;
        _suppressedCount = 0;
        return summary;
    }

    private string? BuildSummaryIfAny(long nowTickMs)
    {
        if (_suppressedCount <= 0 || string.IsNullOrEmpty(_activeMessage))
        {
            return null;
        }

        var elapsedSec = Math.Max(1, (int)Math.Round(Math.Max(0, nowTickMs - _windowStartTickMs) / 1000.0));
        return $"Spike log summary: repeated {_suppressedCount} more times in the last {elapsedSec}s ({_activeMessage})";
    }
}
