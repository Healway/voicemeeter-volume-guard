using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using Xunit;

namespace VoicemeeterVolumeGuard.Tests;

public sealed class OutputMuteGuardPolicyTests
{
    [Theory]
    [InlineData(1, 2)] // Standard
    [InlineData(2, 3)] // Banana
    [InlineData(3, 5)] // Potato
    [InlineData(4, 2)] // Standard x64
    [InlineData(5, 3)] // Banana x64
    [InlineData(6, 5)] // Potato x64
    [InlineData(0, 5)] // Unknown defaults to max 5
    public void GetHardwareBusCount_MapsVoicemeeterTypes(int vmType, int expected)
    {
        Assert.Equal(expected, OutputMuteGuardPolicy.GetHardwareBusCount(vmType));
    }

    [Fact]
    public void ShouldGuardOutputEndpoint_MatchesUnicodeAndExactNames()
    {
        var cfg = new GuardConfig { GuardOutputEndpointsAgainstMute = true };
        var vmOutputs = new[]
        {
            "扬声器 (USB Reference DAC)",
            "HDMI Display Audio (Example GPU)"
        };

        Assert.True(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "扬声器 (USB Reference DAC)",
            "{0.0.0.00000000}.{11111111-1111-1111-1111-111111111111}",
            "{0.0.0.00000000}.{99999999-9999-9999-9999-999999999999}",
            vmOutputs,
            cfg));

        Assert.True(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "hdmi display audio (example gpu)",
            "{0.0.0.00000000}.{22222222-2222-2222-2222-222222222222}",
            "{0.0.0.00000000}.{99999999-9999-9999-9999-999999999999}",
            vmOutputs,
            cfg));
    }

    [Fact]
    public void ShouldGuardOutputEndpoint_StripsDriverPrefixesAndHandlesMmeTruncation()
    {
        var cfg = new GuardConfig { GuardOutputEndpointsAgainstMute = true };
        var vmOutputs = new[]
        {
            "WDM: HDMI Monitor Output (Reference Graphics)",
            "MME: 2 - Living Room Display (AMD High"
        };

        Assert.True(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "HDMI Monitor Output (Reference Graphics)",
            "{dev-1}",
            "{default}",
            vmOutputs,
            cfg));

        Assert.True(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "2 - Living Room Display (AMD High Definition Audio Device)",
            "{dev-2}",
            "{default}",
            vmOutputs,
            cfg));

        // Chinese Windows MME 31-byte truncation (< 20 chars, >= 26 estimated ANSI bytes) still matches.
        Assert.True(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "数字输出 (客厅高保真音频播放器设备)",
            "{dev-cjk}",
            "{default}",
            ["MME: 数字输出 (客厅高保真音频播"],
            cfg));

        // Short strings below byte-width threshold (18 bytes) must not match unrelated devices.
        Assert.False(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "Speakers (Realtek Audio) Extended",
            "{dev-3}",
            "{default}",
            ["KS: Speakers (Realtek)"],
            cfg));
    }

    [Fact]
    public void ShouldGuardOutputEndpoint_RespectsKeywordsAndExclusions()
    {
        var cfg = new GuardConfig
        {
            GuardOutputEndpointsAgainstMute = true,
            OutputEndpointMuteGuardKeywords = ["Living Room Display", "  "],
            DeviceBlacklist = ["Microsoft Streaming Service Proxy", "Blocked DAC"]
        };

        // Matches configured keyword even when Voicemeeter output list is empty.
        Assert.True(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "3 - Living Room Display (HDMI Audio)",
            "{dev-hdmi}",
            "{default}",
            [],
            cfg));

        // Never guards the default playback endpoint.
        Assert.False(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "3 - Living Room Display (HDMI Audio)",
            "{DEFAULT}",
            "{default}",
            ["3 - Living Room Display (HDMI Audio)"],
            cfg));

        // Never guards Voicemeeter / VB-Audio virtual endpoints.
        Assert.False(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "Voicemeeter VAIO3 Input (VB-Audio Voicemeeter VAIO)",
            "{dev-vm}",
            "{default}",
            ["Voicemeeter VAIO3 Input (VB-Audio Voicemeeter VAIO)"],
            cfg));

        // Never guards blacklisted devices even if matched by keyword or VM list.
        Assert.False(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "Blocked DAC Living Room Display",
            "{dev-blocked}",
            "{default}",
            ["Blocked DAC Living Room Display"],
            cfg));

        // Disabled feature returns false for everything.
        cfg.GuardOutputEndpointsAgainstMute = false;
        Assert.False(OutputMuteGuardPolicy.ShouldGuardOutputEndpoint(
            "3 - Living Room Display (HDMI Audio)",
            "{dev-hdmi}",
            "{default}",
            ["3 - Living Room Display (HDMI Audio)"],
            cfg));
    }

    [Fact]
    public void EvaluateAttempt_EnforcesCooldownBackoffAndRecovery()
    {
        var policy = new OutputMuteGuardPolicy(
            minUnmuteIntervalMs: 3_000,
            windowMs: 60_000,
            maxUnmutesPerWindow: 5,
            backoffDurationMs: 60_000);

        const string id = "{dev-hdmi}";

        // First attempt allowed.
        var d0 = policy.EvaluateAttempt(id, 0);
        Assert.True(d0.ShouldUnmute);
        Assert.False(d0.ShouldLogBackoffWarning);
        policy.RecordUnmuteAttempt(id, 0);

        // Within 3s cooldown -> suppressed without backoff warning.
        var d1 = policy.EvaluateAttempt(id, 1_500);
        Assert.False(d1.ShouldUnmute);
        Assert.False(d1.ShouldLogBackoffWarning);

        // Attempts 2..5 succeed at 3s intervals.
        for (var i = 1; i < 5; i++)
        {
            var t = i * 3_000L;
            var d = policy.EvaluateAttempt(id, t);
            Assert.True(d.ShouldUnmute);
            Assert.False(d.ShouldLogBackoffWarning);
            policy.RecordUnmuteAttempt(id, t);
        }

        // 6th attempt inside 60s window triggers backoff warning once.
        var dBackoff = policy.EvaluateAttempt(id, 15_000);
        Assert.False(dBackoff.ShouldUnmute);
        Assert.True(dBackoff.ShouldLogBackoffWarning);

        // Subsequent checks during backoff stay silent.
        var dSuppressed = policy.EvaluateAttempt(id, 25_000);
        Assert.False(dSuppressed.ShouldUnmute);
        Assert.False(dSuppressed.ShouldLogBackoffWarning);

        // Once 60s backoff expires (15_000 + 60_000 = 75_000), recovery resumes.
        var dRecovered = policy.EvaluateAttempt(id, 75_000);
        Assert.True(dRecovered.ShouldUnmute);
        Assert.False(dRecovered.ShouldLogBackoffWarning);

        // Reset clears throttling immediately.
        policy.RecordUnmuteAttempt(id, 75_000);
        Assert.False(policy.EvaluateAttempt(id, 75_500).ShouldUnmute);
        policy.Reset();
        Assert.True(policy.EvaluateAttempt(id, 75_500).ShouldUnmute);
    }

    [Fact]
    public void EvaluateAttempt_FailedAttemptsUseShortRetryAndStillBackOff()
    {
        var policy = new OutputMuteGuardPolicy(
            minUnmuteIntervalMs: 3_000,
            windowMs: 60_000,
            maxUnmutesPerWindow: 5,
            backoffDurationMs: 60_000,
            failedRetryIntervalMs: 1_000);

        const string id = "{dev-transient}";

        Assert.True(policy.EvaluateAttempt(id, 0).ShouldUnmute);
        policy.RecordFailedAttempt(id, 0);

        // Suppressed within 1s failed-retry cooldown, allowed well before 3s success cooldown.
        Assert.False(policy.EvaluateAttempt(id, 500).ShouldUnmute);
        Assert.True(policy.EvaluateAttempt(id, 1_000).ShouldUnmute);
        Assert.True(policy.EvaluateAttempt(id, 4_000).ShouldUnmute);

        // 4 more consecutive failures reach the window cap and trigger 60s backoff.
        for (var i = 1; i < 5; i++)
        {
            var t = i * 1_000L;
            Assert.True(policy.EvaluateAttempt(id, t).ShouldUnmute);
            policy.RecordFailedAttempt(id, t);
        }

        var dBackoff = policy.EvaluateAttempt(id, 5_000);
        Assert.False(dBackoff.ShouldUnmute);
        Assert.True(dBackoff.ShouldLogBackoffWarning);
        Assert.False(policy.EvaluateAttempt(id, 64_999).ShouldUnmute);
        Assert.True(policy.EvaluateAttempt(id, 65_000).ShouldUnmute);
    }

    [Fact]
    public void EvaluateAttempt_WindowExpiryUsesExactBoundary()
    {
        const string id = "{dev-boundary}";

        // Just before 60_000ms elapses, oldest attempt at t=0 is still inside the window -> backoff.
        var beforeExpiry = new OutputMuteGuardPolicy(
            minUnmuteIntervalMs: 3_000,
            windowMs: 60_000,
            maxUnmutesPerWindow: 5,
            backoffDurationMs: 60_000);
        long[] ticks = [0, 3_000, 6_000, 9_000, 12_000];
        foreach (var t in ticks)
        {
            Assert.True(beforeExpiry.EvaluateAttempt(id, t).ShouldUnmute);
            beforeExpiry.RecordUnmuteAttempt(id, t);
        }
        var dBefore = beforeExpiry.EvaluateAttempt(id, 59_999);
        Assert.False(dBefore.ShouldUnmute);
        Assert.True(dBefore.ShouldLogBackoffWarning);

        // At exactly 60_000ms, the attempt at t=0 expires (>= windowMs) -> 6th attempt is allowed.
        var atExpiry = new OutputMuteGuardPolicy(
            minUnmuteIntervalMs: 3_000,
            windowMs: 60_000,
            maxUnmutesPerWindow: 5,
            backoffDurationMs: 60_000);
        foreach (var t in ticks)
        {
            Assert.True(atExpiry.EvaluateAttempt(id, t).ShouldUnmute);
            atExpiry.RecordUnmuteAttempt(id, t);
        }
        var dExact = atExpiry.EvaluateAttempt(id, 60_000);
        Assert.True(dExact.ShouldUnmute);
        Assert.False(dExact.ShouldLogBackoffWarning);
    }
}
