namespace VoicemeeterVolumeGuard.Core.StateMachine;

public readonly record struct AutoRestartScheduleResult(
    long DelayMs,
    long ScheduledAtTickMs,
    bool UsedPostResumeDelay,
    bool DeferredByCooldown);

/// <summary>
/// Deterministic scheduler for debounced Voicemeeter audio engine restarts.
/// Callers pass a monotonic timestamp (Environment.TickCount64) so resume stabilization,
/// cooldown deferral, retries, and max deferral caps are immune to wall-clock adjustments.
/// Not thread-safe; accessed exclusively from GuardEngine's single MTA worker thread.
/// </summary>
public sealed class AutoRestartScheduler
{
    public const long DefaultNormalDebounceMs = 2_500;
    public const long DefaultPostResumeWindowMs = 30_000;
    public const long DefaultPostResumeDebounceMs = 12_000;
    public const long DefaultCooldownMs = 15_000;
    public const long DefaultMaxDeferralMs = 25_000;
    public const long DefaultRetryDelayMs = 3_000;
    public const int DefaultMaxRetryCount = 3;
    public const long MaxConfiguredMs = 3_600_000L;

    private readonly long _normalDebounceMs;
    private readonly long _postResumeWindowMs;
    private readonly long _postResumeDebounceMs;
    private readonly long _cooldownMs;
    private readonly long _maxDeferralMs;
    private readonly long _retryDelayMs;
    private readonly int _maxRetryCount;

    private bool _hasRestarted;
    private long _lastRestartTickMs;
    private bool _hasSystemResume;
    private long _lastSystemResumeTickMs;

    private long _firstPendingQueuedTickMs = -1;
    private long _pendingAtTickMs = -1;
    private string? _pendingReason;
    private int _retryCount;

    public bool HasPending => _pendingAtTickMs >= 0;
    public int RetryCount => _retryCount;

    public AutoRestartScheduler(
        long normalDebounceMs = DefaultNormalDebounceMs,
        long postResumeWindowMs = DefaultPostResumeWindowMs,
        long postResumeDebounceMs = DefaultPostResumeDebounceMs,
        long cooldownMs = DefaultCooldownMs,
        long maxDeferralMs = DefaultMaxDeferralMs,
        long retryDelayMs = DefaultRetryDelayMs,
        int maxRetryCount = DefaultMaxRetryCount)
    {
        _normalDebounceMs = Math.Clamp(normalDebounceMs, 0, MaxConfiguredMs);
        _postResumeWindowMs = Math.Clamp(postResumeWindowMs, 0, MaxConfiguredMs);
        _postResumeDebounceMs = Math.Clamp(postResumeDebounceMs, _normalDebounceMs, MaxConfiguredMs);
        _maxDeferralMs = Math.Clamp(maxDeferralMs, _postResumeDebounceMs, MaxConfiguredMs);
        _cooldownMs = Math.Clamp(cooldownMs, 0, _maxDeferralMs);
        _retryDelayMs = Math.Clamp(retryDelayMs, 0, MaxConfiguredMs);
        _maxRetryCount = Math.Clamp(maxRetryCount, 0, 10);
    }

    public bool IsInPostResumeWindow(long nowTickMs) =>
        _hasSystemResume &&
        nowTickMs >= _lastSystemResumeTickMs &&
        (nowTickMs - _lastSystemResumeTickMs) < _postResumeWindowMs;

    /// <summary>
    /// Clears any pending auto-restart and resets the failure retry counter.
    /// </summary>
    public void ClearPending()
    {
        _firstPendingQueuedTickMs = -1;
        _pendingAtTickMs = -1;
        _pendingReason = null;
        _retryCount = 0;
    }

    /// <summary>
    /// Records a system resume event. Re-anchors the deferral budget for the new wake cycle and,
    /// if a restart is already pending (for example, DisplayWake arrived slightly ahead of WM_POWERBROADCAST),
    /// pushes it out to at least the post-resume stabilization delay (subject to max deferral and cooldown).
    /// Returns true if a pending restart was extended.
    /// </summary>
    public bool RecordSystemResume(long nowTickMs)
    {
        _lastSystemResumeTickMs = _hasSystemResume ? Math.Max(_lastSystemResumeTickMs, nowTickMs) : nowTickMs;
        _hasSystemResume = true;

        if (_pendingAtTickMs < 0)
        {
            return false;
        }

        // Each new wake cycle receives its own deferral budget so a previous wake cap
        // cannot truncate the new stabilization delay down to 0 ms.
        _firstPendingQueuedTickMs = nowTickMs;

        var desired = nowTickMs + _postResumeDebounceMs;
        var cap = _firstPendingQueuedTickMs + _maxDeferralMs;
        var bounded = Math.Max(nowTickMs, Math.Min(desired, cap));
        var target = Math.Max(_pendingAtTickMs, bounded);

        if (_hasRestarted)
        {
            var cooldownEnd = _lastRestartTickMs + _cooldownMs;
            if (target < cooldownEnd)
            {
                target = cooldownEnd;
            }
        }

        if (target > _pendingAtTickMs)
        {
            _pendingAtTickMs = target;
            return true;
        }

        return false;
    }

    public void RecordEngineRestarted(long nowTickMs, bool clearPending = true)
    {
        _lastRestartTickMs = _hasRestarted ? Math.Max(_lastRestartTickMs, nowTickMs) : nowTickMs;
        _hasRestarted = true;
        _retryCount = 0;

        if (clearPending)
        {
            ClearPending();
        }
        else if (_pendingAtTickMs >= 0)
        {
            // Keep any surviving pending event from being prematurely truncated by an old anchor.
            _firstPendingQueuedTickMs = nowTickMs;
        }
    }

    public AutoRestartScheduleResult Schedule(long nowTickMs, string reason, bool isSystemResume = false)
    {
        if (isSystemResume)
        {
            _lastSystemResumeTickMs = _hasSystemResume ? Math.Max(_lastSystemResumeTickMs, nowTickMs) : nowTickMs;
            _hasSystemResume = true;
            // New wake cycle starts a fresh deferral cap budget.
            _firstPendingQueuedTickMs = nowTickMs;
        }

        _retryCount = 0;

        var usePostResume = isSystemResume || IsInPostResumeWindow(nowTickMs);
        var debounceMs = usePostResume ? _postResumeDebounceMs : _normalDebounceMs;

        if (_firstPendingQueuedTickMs < 0)
        {
            _firstPendingQueuedTickMs = nowTickMs;
        }

        var desired = nowTickMs + debounceMs;
        var cap = _firstPendingQueuedTickMs + _maxDeferralMs;
        var bounded = Math.Max(nowTickMs, Math.Min(desired, cap));
        var target = _pendingAtTickMs >= 0 ? Math.Max(_pendingAtTickMs, bounded) : bounded;

        var deferredByCooldown = false;
        if (_hasRestarted)
        {
            var cooldownEnd = _lastRestartTickMs + _cooldownMs;
            if (target < cooldownEnd)
            {
                target = cooldownEnd;
                deferredByCooldown = true;
            }
            else if (target == cooldownEnd && bounded < cooldownEnd)
            {
                deferredByCooldown = true;
            }
        }

        _pendingAtTickMs = target;
        _pendingReason = string.IsNullOrWhiteSpace(reason) ? "auto" : reason;

        return new AutoRestartScheduleResult(
            DelayMs: Math.Max(0, target - nowTickMs),
            ScheduledAtTickMs: target,
            UsedPostResumeDelay: usePostResume,
            DeferredByCooldown: deferredByCooldown);
    }

    /// <summary>
    /// Schedules a short-delay retry after an auto-restart attempt fails (for example, Voicemeeter
    /// is still reinitializing right after resume). Enforces MaxRetryCount and active cooldown.
    /// </summary>
    public bool TryScheduleRetry(long nowTickMs, string reason, out long delayMs, out int attempt)
    {
        if (_retryCount >= _maxRetryCount)
        {
            delayMs = 0;
            attempt = _retryCount;
            return false;
        }

        _retryCount++;
        attempt = _retryCount;
        _firstPendingQueuedTickMs = nowTickMs;

        var target = nowTickMs + _retryDelayMs;
        if (_hasRestarted)
        {
            var cooldownEnd = _lastRestartTickMs + _cooldownMs;
            if (target < cooldownEnd)
            {
                target = cooldownEnd;
            }
        }

        _pendingAtTickMs = target;
        _pendingReason = string.IsNullOrWhiteSpace(reason) ? "auto" : reason;
        delayMs = Math.Max(0, target - nowTickMs);
        return true;
    }

    public bool TryConsumeDue(long nowTickMs, out string reason, out bool deferredByCooldown)
    {
        if (_pendingAtTickMs < 0 || nowTickMs < _pendingAtTickMs)
        {
            reason = string.Empty;
            deferredByCooldown = false;
            return false;
        }

        // Double cooldown guard in case a manual restart occurred after scheduling.
        if (_hasRestarted)
        {
            var cooldownEnd = _lastRestartTickMs + _cooldownMs;
            if (nowTickMs < cooldownEnd)
            {
                _pendingAtTickMs = cooldownEnd;
                reason = string.Empty;
                deferredByCooldown = true;
                return false;
            }
        }

        reason = _pendingReason ?? "auto";
        // Preserve _retryCount until RecordEngineRestarted succeeds or a fresh Schedule() arrives.
        _firstPendingQueuedTickMs = -1;
        _pendingAtTickMs = -1;
        _pendingReason = null;
        deferredByCooldown = false;
        return true;
    }
}
