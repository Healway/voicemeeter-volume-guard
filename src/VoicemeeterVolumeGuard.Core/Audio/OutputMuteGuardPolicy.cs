using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.Core.Audio;

public readonly record struct OutputUnmuteAttemptDecision(bool ShouldUnmute, bool ShouldLogBackoffWarning);

/// <summary>
/// Filters Voicemeeter physical hardware output endpoints eligible for unexpected-mute recovery
/// and applies per-device cooldown and backoff throttling to avoid fighting intentional mutes.
/// </summary>
public sealed class OutputMuteGuardPolicy
{
    public const int DefaultMinUnmuteIntervalMs = 3_000;
    public const int DefaultFailedRetryIntervalMs = 1_000;
    public const int DefaultWindowMs = 60_000;
    public const int DefaultMaxUnmutesPerWindow = 5;
    public const int DefaultBackoffDurationMs = 60_000;
    private const int MinPrefixByteWidth = 26;

    private static readonly string[] DriverPrefixes = ["wdm:", "mme:", "ks:", "asio:"];

    private readonly long _minUnmuteIntervalMs;
    private readonly long _failedRetryIntervalMs;
    private readonly long _windowMs;
    private readonly int _maxUnmutesPerWindow;
    private readonly long _backoffDurationMs;
    private readonly Dictionary<string, DeviceThrottleState> _states = new(StringComparer.OrdinalIgnoreCase);

    public OutputMuteGuardPolicy(
        int minUnmuteIntervalMs = DefaultMinUnmuteIntervalMs,
        int windowMs = DefaultWindowMs,
        int maxUnmutesPerWindow = DefaultMaxUnmutesPerWindow,
        int backoffDurationMs = DefaultBackoffDurationMs,
        int failedRetryIntervalMs = DefaultFailedRetryIntervalMs)
    {
        _minUnmuteIntervalMs = Math.Max(0, minUnmuteIntervalMs);
        _failedRetryIntervalMs = Math.Max(0, failedRetryIntervalMs);
        _windowMs = Math.Max(1, windowMs);
        _maxUnmutesPerWindow = Math.Max(1, maxUnmutesPerWindow);
        _backoffDurationMs = Math.Max(0, backoffDurationMs);
    }

    public static int GetHardwareBusCount(int voicemeeterType) => voicemeeterType switch
    {
        1 or 4 => 2, // Standard / Standard x64
        2 or 5 => 3, // Banana / Banana x64
        3 or 6 => 5, // Potato / Potato x64
        _ => 5
    };

    public static bool ShouldGuardOutputEndpoint(
        string? endpointName,
        string? endpointId,
        string? defaultDeviceId,
        IReadOnlyCollection<string> voicemeeterHardwareOutputs,
        GuardConfig config)
    {
        if (!config.GuardOutputEndpointsAgainstMute || string.IsNullOrWhiteSpace(endpointName))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(endpointId) &&
            !string.IsNullOrWhiteSpace(defaultDeviceId) &&
            string.Equals(endpointId.Trim(), defaultDeviceId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var trimmedEndpoint = endpointName.Trim();

        if (trimmedEndpoint.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
            trimmedEndpoint.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var blocked in config.DeviceBlacklist)
        {
            if (string.IsNullOrWhiteSpace(blocked)) continue;
            var token = blocked.Trim();
            if (string.Equals(trimmedEndpoint, token, StringComparison.OrdinalIgnoreCase) ||
                trimmedEndpoint.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var keyword in config.OutputEndpointMuteGuardKeywords)
        {
            if (string.IsNullOrWhiteSpace(keyword)) continue;
            if (trimmedEndpoint.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var endpointByteWidth = EstimateAnsiByteWidth(trimmedEndpoint);
        foreach (var rawVmName in voicemeeterHardwareOutputs)
        {
            var cleanedVmName = CleanVoicemeeterOutputName(rawVmName);
            if (string.IsNullOrEmpty(cleanedVmName)) continue;

            if (string.Equals(trimmedEndpoint, cleanedVmName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // WinMM (MME) truncates device names at 31 bytes; CJK chars use 2 bytes under CP936.
            if (EstimateAnsiByteWidth(cleanedVmName) >= MinPrefixByteWidth &&
                trimmedEndpoint.StartsWith(cleanedVmName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (endpointByteWidth >= MinPrefixByteWidth &&
                cleanedVmName.StartsWith(trimmedEndpoint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public OutputUnmuteAttemptDecision EvaluateAttempt(string deviceId, long nowTickMs)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new OutputUnmuteAttemptDecision(ShouldUnmute: false, ShouldLogBackoffWarning: false);
        }

        if (!_states.TryGetValue(deviceId, out var state))
        {
            return new OutputUnmuteAttemptDecision(ShouldUnmute: true, ShouldLogBackoffWarning: false);
        }

        PruneExpiredTicks(state, nowTickMs);

        if (state.BackoffUntilTickMs > 0)
        {
            if (nowTickMs < state.BackoffUntilTickMs)
            {
                return new OutputUnmuteAttemptDecision(ShouldUnmute: false, ShouldLogBackoffWarning: false);
            }
            state.BackoffUntilTickMs = 0;
        }

        if (state.HasAttempted && nowTickMs < state.NextAllowedAttemptTickMs)
        {
            return new OutputUnmuteAttemptDecision(ShouldUnmute: false, ShouldLogBackoffWarning: false);
        }

        if (state.AttemptTicks.Count >= _maxUnmutesPerWindow)
        {
            state.BackoffUntilTickMs = nowTickMs + _backoffDurationMs;
            state.AttemptTicks.Clear();
            return new OutputUnmuteAttemptDecision(ShouldUnmute: false, ShouldLogBackoffWarning: true);
        }

        return new OutputUnmuteAttemptDecision(ShouldUnmute: true, ShouldLogBackoffWarning: false);
    }

    public void RecordUnmuteAttempt(string deviceId, long nowTickMs)
    {
        RecordAttemptInternal(deviceId, nowTickMs, _minUnmuteIntervalMs);
    }

    public void RecordFailedAttempt(string deviceId, long nowTickMs)
    {
        RecordAttemptInternal(deviceId, nowTickMs, _failedRetryIntervalMs);
    }

    public void Reset()
    {
        _states.Clear();
    }

    private void RecordAttemptInternal(string deviceId, long nowTickMs, long cooldownMs)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        if (!_states.TryGetValue(deviceId, out var state))
        {
            state = new DeviceThrottleState();
            _states[deviceId] = state;
        }

        PruneExpiredTicks(state, nowTickMs);
        state.AttemptTicks.Enqueue(nowTickMs);
        state.NextAllowedAttemptTickMs = nowTickMs + cooldownMs;
        state.HasAttempted = true;
    }

    private void PruneExpiredTicks(DeviceThrottleState state, long nowTickMs)
    {
        while (state.AttemptTicks.Count > 0 && (nowTickMs - state.AttemptTicks.Peek()) >= _windowMs)
        {
            state.AttemptTicks.Dequeue();
        }
    }

    private static int EstimateAnsiByteWidth(string value)
    {
        var width = 0;
        foreach (var ch in value)
        {
            width += ch <= 0x7F ? 1 : 2;
        }
        return width;
    }

    private static string CleanVoicemeeterOutputName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
        var s = rawName.Trim();
        foreach (var prefix in DriverPrefixes)
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..].Trim();
                break;
            }
        }
        return s == "-" ? string.Empty : s;
    }

    private sealed class DeviceThrottleState
    {
        public Queue<long> AttemptTicks { get; } = new();
        public bool HasAttempted { get; set; }
        public long NextAllowedAttemptTickMs { get; set; }
        public long BackoffUntilTickMs { get; set; }
    }
}
