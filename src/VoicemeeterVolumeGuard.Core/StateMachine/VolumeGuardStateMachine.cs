using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.Core.StateMachine;

public sealed record GuardDecision(
    bool Ignored,
    int? RevertToPercent,
    bool SyncVoicemeeter,
    int? PersistVolumePercent,
    bool RestartAudioEngine,
    int ThrottledDelayMs,
    bool BlockedSpike,
    string? LogMessage)
{
    public static GuardDecision Ignore(string? reason = null) =>
        new(true, null, false, null, false, 0, false, reason);
}

/// <summary>
/// Deterministic spike-guard state machine.
/// Callers should pass a monotonic timestamp (e.g. DateTimeOffset.FromUnixTimeMilliseconds(Environment.TickCount64))
/// so grace and backoff windows are immune to wall-clock adjustments.
/// </summary>
public sealed class VolumeGuardStateMachine
{
    public static readonly Guid SelfEventContext = new("7D8B62F0-3B9A-4A9E-9A55-12E6C4042F11");

    private GuardConfig _config;
    private readonly Queue<DateTimeOffset> _recentReverts = new();
    private DateTimeOffset _graceUntil = DateTimeOffset.MinValue;
    private string _graceReason = string.Empty;
    private int _suppressedBackoffCount;

    public int LastSafeVolumePercent { get; private set; }
    public bool IsPaused { get; private set; }
    public bool CeilingTemporarilyUnlocked { get; private set; }
    public long BlockedSpikeCount { get; private set; }

    public VolumeGuardStateMachine(GuardConfig config, int initialSafeVolumePercent)
    {
        _config = config.Clone();
        _config.Normalize();
        LastSafeVolumePercent = ClampInitialSafeVolume(initialSafeVolumePercent, _config);
    }

    public bool IsInGraceWindow(DateTimeOffset monotonicNow) => monotonicNow < _graceUntil;

    public int? UpdateConfig(GuardConfig newConfig)
    {
        _config = newConfig.Clone();
        _config.Normalize();
        return ClampSafeMemoryToCeilingIfActive();
    }

    public void SetPaused(bool paused) => IsPaused = paused;

    public int? SetCeilingTemporarilyUnlocked(bool unlocked)
    {
        CeilingTemporarilyUnlocked = unlocked;
        return unlocked ? null : ClampSafeMemoryToCeilingIfActive();
    }

    public GuardDecision OnStartupReady(int currentVolumePercent, bool currentMuted, DateTimeOffset monotonicNow)
    {
        currentVolumePercent = Math.Clamp(currentVolumePercent, 0, 100);
        ExtendGrace(monotonicNow, _config.StartupGraceSeconds, "startup");

        var shouldRestart = _config.RestartAudioEngineOnAppLaunch;

        if (IsPaused)
        {
            return new GuardDecision(false, null, false, null, shouldRestart, 0, false,
                $"Startup ready (paused). Current volume: {currentVolumePercent}%, safe memory: {LastSafeVolumePercent}%.");
        }

        if (_config.ApplyInitialVolumeOnStartup)
        {
            var target = ClampSafeTarget(LastSafeVolumePercent);
            if (currentVolumePercent != target)
            {
                var jump = currentVolumePercent - target;
                var isSpike = _config.EnableSpikeGuard &&
                              currentVolumePercent >= _config.SpikeThresholdPercent &&
                              jump >= _config.StepJumpThresholdPercent;
                if (isSpike)
                {
                    BlockedSpikeCount++;
                }
                var msg = isSpike
                    ? $"Spike blocked [startup]: {target}% -> {currentVolumePercent}% (jump +{jump}%). Reverting to {target}%."
                    : $"Startup apply initial/remembered volume: {currentVolumePercent}% -> {target}%.";
                return BuildRevertDecision(monotonicNow, currentVolumePercent, target, msg,
                    restartAudioEngine: shouldRestart, isSpike: isSpike);
            }
        }

        var check = EvaluateVolume(currentVolumePercent, currentMuted, Guid.Empty, monotonicNow, "startup");
        return check with { RestartAudioEngine = shouldRestart };
    }

    public GuardDecision OnEngineRestarted(int currentVolumePercent, bool currentMuted, DateTimeOffset monotonicNow)
    {
        ExtendGrace(monotonicNow, _config.StartupGraceSeconds, "engine-restart");
        return EvaluateVolume(currentVolumePercent, currentMuted, Guid.Empty, monotonicNow, "engine-restart");
    }

    public GuardDecision OnSystemResume(int currentVolumePercent, bool currentMuted, DateTimeOffset monotonicNow)
    {
        ExtendGrace(monotonicNow, _config.ResumeGraceSeconds, "system-resume");
        var decision = EvaluateVolume(currentVolumePercent, currentMuted, Guid.Empty, monotonicNow, "system-resume");
        return decision with { RestartAudioEngine = _config.RestartAudioEngineOnResume };
    }

    public GuardDecision OnDeviceChanged(string? deviceName, int currentVolumePercent, bool currentMuted, DateTimeOffset monotonicNow)
    {
        ExtendGrace(monotonicNow, _config.DeviceChangeGraceSeconds, "device-change");
        var decision = EvaluateVolume(currentVolumePercent, currentMuted, Guid.Empty, monotonicNow,
            $"device-change({deviceName ?? "unknown"})");
        return decision with { RestartAudioEngine = _config.RestartAudioEngineOnDeviceChange };
    }

    public GuardDecision OnVolumeNotification(
        int newVolumePercent,
        bool isMuted,
        Guid eventContext,
        DateTimeOffset monotonicNow)
    {
        if (eventContext == SelfEventContext)
        {
            return GuardDecision.Ignore();
        }

        return EvaluateVolume(newVolumePercent, isMuted, eventContext, monotonicNow, "notify");
    }

    private GuardDecision EvaluateVolume(
        int rawPercent,
        bool isMuted,
        Guid eventContext,
        DateTimeOffset monotonicNow,
        string source)
    {
        _ = eventContext;
        var newVol = Math.Clamp(rawPercent, 0, 100);

        if (IsPaused)
        {
            return GuardDecision.Ignore();
        }

        var previousSafe = LastSafeVolumePercent;
        var jump = newVol - previousSafe;
        var inGrace = IsInGraceWindow(monotonicNow);

        if (_config.EnableSpikeGuard)
        {
            // Rule 1: High-volume spike zone (e.g. 98..100%) with abrupt single-step jump.
            // CRITICAL: Never write newVol into LastSafeVolumePercent before this check passes.
            if (newVol >= _config.SpikeThresholdPercent && jump >= _config.StepJumpThresholdPercent)
            {
                var safeTarget = ClampSafeTarget(previousSafe);
                BlockedSpikeCount++;
                return BuildRevertDecision(monotonicNow, newVol, safeTarget,
                    $"Spike blocked [{source}]: {previousSafe}% -> {newVol}% (jump +{jump}%). Reverting to {safeTarget}%.",
                    restartAudioEngine: false, isSpike: true);
            }

            // Rule 2: Grace period jump guard (startup, engine restart, device change, system resume).
            if (inGrace && jump >= _config.StepJumpThresholdPercent)
            {
                var safeTarget = ClampSafeTarget(previousSafe);
                BlockedSpikeCount++;
                return BuildRevertDecision(monotonicNow, newVol, safeTarget,
                    $"Grace-window jump blocked [{source}/{_graceReason}]: {previousSafe}% -> {newVol}% (jump +{jump}%). Reverting to {safeTarget}%.",
                    restartAudioEngine: false, isSpike: true);
            }

            // Rule 3: Large single-step jump outside grace period landing in loud zone (e.g. >= 80%).
            if (jump >= _config.LargeJumpThresholdPercent && newVol >= _config.LargeJumpFloorPercent)
            {
                var safeTarget = ClampSafeTarget(previousSafe);
                BlockedSpikeCount++;
                return BuildRevertDecision(monotonicNow, newVol, safeTarget,
                    $"Large jump blocked [{source}]: {previousSafe}% -> {newVol}% (jump +{jump}%). Reverting to {safeTarget}%.",
                    restartAudioEngine: false, isSpike: true);
            }
        }

        // Rule 4: Optional hard ceiling (unless temporarily unlocked from tray).
        if (_config.EnableHardCeiling && !CeilingTemporarilyUnlocked && newVol > _config.HardCeilingPercent)
        {
            var ceilingTarget = _config.HardCeilingPercent;
            var changedSafe = previousSafe != ceilingTarget;
            if (changedSafe)
            {
                LastSafeVolumePercent = ceilingTarget;
            }
            return BuildRevertDecision(monotonicNow, newVol, ceilingTarget,
                $"Hard ceiling clamped [{source}]: {newVol}% -> {ceilingTarget}%.",
                restartAudioEngine: false, isSpike: false,
                persistVolume: (_config.RememberVolume && changedSafe) ? ceilingTarget : null);
        }

        // Passed all guard checks: now it is safe to update remembered volume.
        int? persist = null;
        if (newVol != previousSafe)
        {
            LastSafeVolumePercent = newVol;
            if (_config.RememberVolume)
            {
                persist = newVol;
            }
        }

        return new GuardDecision(
            Ignored: false,
            RevertToPercent: null,
            SyncVoicemeeter: _config.HasFaderSyncTargets,
            PersistVolumePercent: persist,
            RestartAudioEngine: false,
            ThrottledDelayMs: 0,
            BlockedSpike: false,
            LogMessage: null);
    }

    private GuardDecision BuildRevertDecision(
        DateTimeOffset monotonicNow,
        int observedPercent,
        int targetPercent,
        string baseMessage,
        bool restartAudioEngine,
        bool isSpike,
        int? persistVolume = null)
    {
        var window = TimeSpan.FromSeconds(_config.BackoffWindowSeconds);
        while (_recentReverts.Count > 0 && (monotonicNow - _recentReverts.Peek()) > window)
        {
            _recentReverts.Dequeue();
        }

        _recentReverts.Enqueue(monotonicNow);

        var throttleMs = 0;
        string? logMessage = baseMessage;

        if (_recentReverts.Count > _config.BackoffMaxRevertsInWindow)
        {
            throttleMs = _config.BackoffThrottleMs;
            _suppressedBackoffCount++;
            if (_suppressedBackoffCount == 1 || _suppressedBackoffCount % 25 == 0)
            {
                logMessage = $"{baseMessage} [BACKOFF active: {_recentReverts.Count} reverts in {_config.BackoffWindowSeconds}s, suppressed={_suppressedBackoffCount}, throttle={throttleMs}ms]";
            }
            else
            {
                logMessage = null;
            }
        }
        else if (_suppressedBackoffCount > 0)
        {
            logMessage = $"{baseMessage} [BACKOFF recovered after {_suppressedBackoffCount} throttled events]";
            _suppressedBackoffCount = 0;
        }

        _ = observedPercent;
        return new GuardDecision(
            Ignored: false,
            RevertToPercent: targetPercent,
            SyncVoicemeeter: _config.HasFaderSyncTargets,
            PersistVolumePercent: persistVolume,
            RestartAudioEngine: restartAudioEngine,
            ThrottledDelayMs: throttleMs,
            BlockedSpike: isSpike,
            LogMessage: logMessage);
    }

    private int? ClampSafeMemoryToCeilingIfActive()
    {
        if (_config.EnableHardCeiling && !CeilingTemporarilyUnlocked && LastSafeVolumePercent > _config.HardCeilingPercent)
        {
            LastSafeVolumePercent = _config.HardCeilingPercent;
            return _config.RememberVolume ? LastSafeVolumePercent : null;
        }
        return null;
    }

    private void ExtendGrace(DateTimeOffset monotonicNow, int seconds, string reason)
    {
        if (seconds <= 0) return;
        var candidate = monotonicNow.AddSeconds(seconds);
        if (candidate > _graceUntil)
        {
            _graceUntil = candidate;
            _graceReason = reason;
        }
    }

    private int ClampSafeTarget(int volumePercent)
    {
        var clamped = Math.Clamp(volumePercent, 0, 100);
        if (_config.EnableHardCeiling && !CeilingTemporarilyUnlocked && clamped > _config.HardCeilingPercent)
        {
            return _config.HardCeilingPercent;
        }
        return clamped;
    }

    private static int ClampInitialSafeVolume(int initialSafeVolumePercent, GuardConfig config)
    {
        var v = Math.Clamp(initialSafeVolumePercent, 0, 100);
        if (config.EnableSpikeGuard && v >= config.SpikeThresholdPercent)
        {
            v = Math.Clamp(config.InitialVolumePercent, 0, Math.Max(0, config.SpikeThresholdPercent - 1));
        }
        if (config.EnableHardCeiling && v > config.HardCeilingPercent)
        {
            v = config.HardCeilingPercent;
        }
        return v;
    }
}
