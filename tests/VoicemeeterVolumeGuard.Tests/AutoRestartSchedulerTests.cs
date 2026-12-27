using VoicemeeterVolumeGuard.Core.StateMachine;
using Xunit;

namespace VoicemeeterVolumeGuard.Tests;

public sealed class AutoRestartSchedulerTests
{
    [Fact]
    public void NormalEvents_UseShortDebounceAndCoalesce()
    {
        var scheduler = new AutoRestartScheduler();

        var first = scheduler.Schedule(1_000, "display-wake");
        Assert.Equal(2_500, first.DelayMs);
        Assert.Equal(3_500, first.ScheduledAtTickMs);
        Assert.False(first.UsedPostResumeDelay);
        Assert.False(first.DeferredByCooldown);

        var second = scheduler.Schedule(2_000, "device-reconnect(USB)");
        Assert.Equal(2_500, second.DelayMs);
        Assert.Equal(4_500, second.ScheduledAtTickMs);
        Assert.False(second.UsedPostResumeDelay);

        Assert.False(scheduler.TryConsumeDue(4_499, out _, out var deferredEarly));
        Assert.False(deferredEarly);
        Assert.True(scheduler.TryConsumeDue(4_500, out var reason, out var deferredDue));
        Assert.False(deferredDue);
        Assert.Equal("device-reconnect(USB)", reason);
        Assert.False(scheduler.HasPending);
    }

    [Fact]
    public void PostResumeWindow_Uses12sDebounceAndSlidesOnLateReconnect()
    {
        var scheduler = new AutoRestartScheduler();

        var wake = scheduler.Schedule(10_000, "system-resume", isSystemResume: true);
        Assert.Equal(12_000, wake.DelayMs);
        Assert.Equal(22_000, wake.ScheduledAtTickMs);
        Assert.True(wake.UsedPostResumeDelay);
        Assert.True(scheduler.IsInPostResumeWindow(39_999));
        Assert.False(scheduler.IsInPostResumeWindow(40_000));

        // Late USB speaker reconnect 4s after resume extends the stabilization delay.
        var reconnect = scheduler.Schedule(14_000, "device-reconnect(DAC)");
        Assert.Equal(12_000, reconnect.DelayMs);
        Assert.Equal(26_000, reconnect.ScheduledAtTickMs);
        Assert.True(reconnect.UsedPostResumeDelay);

        Assert.False(scheduler.TryConsumeDue(25_999, out _, out _));
        Assert.True(scheduler.TryConsumeDue(26_000, out var reason, out _));
        Assert.Equal("device-reconnect(DAC)", reason);
    }

    [Fact]
    public void TwoStageSystemResume_ReanchorsAfterBlockingRebind()
    {
        var scheduler = new AutoRestartScheduler();

        // Simulate WM_POWERBROADCAST arriving at t=10_000, followed by 8.15s blocking rebind.
        Assert.False(scheduler.RecordSystemResume(10_000));
        Assert.False(scheduler.RecordSystemResume(18_150));

        var wake = scheduler.Schedule(18_150, "system-resume", isSystemResume: true);
        Assert.Equal(12_000, wake.DelayMs);
        Assert.Equal(30_150, wake.ScheduledAtTickMs);
        Assert.True(wake.UsedPostResumeDelay);
        Assert.False(scheduler.TryConsumeDue(30_149, out _, out _));
        Assert.True(scheduler.TryConsumeDue(30_150, out var reason, out _));
        Assert.Equal("system-resume", reason);
    }

    [Fact]
    public void RecordSystemResume_ExtendsEarlyDisplayWakeRestart()
    {
        var scheduler = new AutoRestartScheduler();

        var early = scheduler.Schedule(10_000, "display-wake");
        Assert.Equal(12_500, early.ScheduledAtTickMs);

        // WM_POWERBROADCAST arrives 1s after DisplayWake.
        var extended = scheduler.RecordSystemResume(11_000);
        Assert.True(extended);
        Assert.False(scheduler.TryConsumeDue(12_500, out _, out _));
        Assert.False(scheduler.TryConsumeDue(22_999, out _, out _));
        Assert.True(scheduler.TryConsumeDue(23_000, out var reason, out _));
        Assert.Equal("display-wake", reason);

        // Recording resume with no pending restart returns false.
        Assert.False(scheduler.RecordSystemResume(30_000));
    }

    [Fact]
    public void ContinuousJitter_CapsDeferralAtMaxDeferralMs()
    {
        var scheduler = new AutoRestartScheduler();

        // First queued at t=0 -> hard cap is t=25_000.
        var first = scheduler.Schedule(0, "system-resume", isSystemResume: true);
        Assert.Equal(12_000, first.ScheduledAtTickMs);

        var r2 = scheduler.Schedule(10_000, "reconnect-1");
        Assert.Equal(22_000, r2.ScheduledAtTickMs);

        var r3 = scheduler.Schedule(18_000, "reconnect-2");
        Assert.Equal(25_000, r3.ScheduledAtTickMs);

        var r4 = scheduler.Schedule(24_000, "reconnect-3");
        Assert.Equal(25_000, r4.ScheduledAtTickMs);
        Assert.Equal(1_000, r4.DelayMs);

        Assert.True(scheduler.TryConsumeDue(25_000, out var reason, out _));
        Assert.Equal("reconnect-3", reason);
    }

    [Fact]
    public void SecondSystemResume_ResetsDeferralCapBudget()
    {
        var scheduler = new AutoRestartScheduler();

        var wake1 = scheduler.Schedule(0, "system-resume", isSystemResume: true);
        Assert.Equal(12_000, wake1.ScheduledAtTickMs);
        Assert.Equal(22_000, scheduler.Schedule(10_000, "reconnect-1").ScheduledAtTickMs);

        // A brand-new sleep/wake cycle near the old 25s cap must still get a full 12s delay.
        var wake2 = scheduler.Schedule(24_000, "system-resume", isSystemResume: true);
        Assert.Equal(12_000, wake2.DelayMs);
        Assert.Equal(36_000, wake2.ScheduledAtTickMs);
        Assert.False(scheduler.TryConsumeDue(25_000, out _, out _));
        Assert.True(scheduler.TryConsumeDue(36_000, out var reason, out _));
        Assert.Equal("system-resume", reason);
    }

    [Fact]
    public void LateReconnectDuringCooldown_IsQueuedInsteadOfDropped()
    {
        var scheduler = new AutoRestartScheduler();

        scheduler.RecordEngineRestarted(10_000, clearPending: true);

        // Reconnect arrives 3s into 15s cooldown -> deferred to t=25_000 (cooldown end).
        var deferred = scheduler.Schedule(13_000, "device-reconnect(HDMI)");
        Assert.True(deferred.DeferredByCooldown);
        Assert.Equal(25_000, deferred.ScheduledAtTickMs);
        Assert.Equal(12_000, deferred.DelayMs);

        // A second event hitting the same cooldown ceiling should still report DeferredByCooldown.
        var deferred2 = scheduler.Schedule(14_000, "device-reconnect(USB)");
        Assert.True(deferred2.DeferredByCooldown);
        Assert.Equal(25_000, deferred2.ScheduledAtTickMs);

        Assert.False(scheduler.TryConsumeDue(24_999, out _, out _));
        Assert.True(scheduler.TryConsumeDue(25_000, out var reason, out _));
        Assert.Equal("device-reconnect(USB)", reason);
    }

    [Fact]
    public void RecordEngineRestarted_ClearsPendingOrReanchorsWhenPreserved()
    {
        var scheduler = new AutoRestartScheduler();

        scheduler.Schedule(1_000, "display-wake");
        Assert.True(scheduler.HasPending);

        scheduler.RecordEngineRestarted(2_000, clearPending: true);
        Assert.False(scheduler.HasPending);
        Assert.False(scheduler.TryConsumeDue(10_000, out _, out _));

        // Preserving pending after a manual restart defers consumption to cooldown end and re-anchors cap.
        scheduler.Schedule(20_000, "display-wake"); // target = 22_500
        scheduler.RecordEngineRestarted(21_000, clearPending: false); // cooldown end = 36_000
        Assert.True(scheduler.HasPending);
        Assert.False(scheduler.TryConsumeDue(22_500, out _, out var deferredByCooldown));
        Assert.True(deferredByCooldown);
        // Subsequent checks before cooldownEnd simply wait without re-reporting deferral.
        Assert.False(scheduler.TryConsumeDue(35_999, out _, out var deferredAgain));
        Assert.False(deferredAgain);
        Assert.True(scheduler.TryConsumeDue(36_000, out var reason, out var deferredFinal));
        Assert.False(deferredFinal);
        Assert.Equal("display-wake", reason);
    }

    [Fact]
    public void FailedRestarts_RetryUpToMaxCountAndRespectCooldown()
    {
        var scheduler = new AutoRestartScheduler();
        scheduler.RecordEngineRestarted(0, clearPending: true);

        // First scheduled run at t=20_000 (past 15s cooldown).
        scheduler.Schedule(20_000, "system-resume", isSystemResume: true);
        Assert.True(scheduler.TryConsumeDue(32_000, out var r1, out _));
        Assert.Equal("system-resume", r1);

        // Attempts 1, 2, 3 succeed at +3s intervals; attempt 4 is rejected.
        Assert.True(scheduler.TryScheduleRetry(32_000, r1, out var d1, out var a1));
        Assert.Equal(3_000, d1);
        Assert.Equal(1, a1);
        Assert.True(scheduler.TryConsumeDue(35_000, out _, out _));

        Assert.True(scheduler.TryScheduleRetry(35_000, r1, out var d2, out var a2));
        Assert.Equal(3_000, d2);
        Assert.Equal(2, a2);
        Assert.True(scheduler.TryConsumeDue(38_000, out _, out _));

        Assert.True(scheduler.TryScheduleRetry(38_000, r1, out var d3, out var a3));
        Assert.Equal(3_000, d3);
        Assert.Equal(3, a3);
        Assert.True(scheduler.TryConsumeDue(41_000, out _, out _));

        Assert.False(scheduler.TryScheduleRetry(41_000, r1, out var d4, out var a4));
        Assert.Equal(0, d4);
        Assert.Equal(3, a4);

        // Successful restart resets retry counter.
        scheduler.RecordEngineRestarted(42_000, clearPending: true);
        Assert.Equal(0, scheduler.RetryCount);
        Assert.True(scheduler.TryScheduleRetry(42_000, "system-resume", out var dAfterSuccess, out var aAfterSuccess));
        Assert.Equal(15_000, dAfterSuccess); // respects active 15s cooldown
        Assert.Equal(1, aAfterSuccess);
    }

    [Fact]
    public void ClearPending_ResetsQueuedRestartAndRetryCounter()
    {
        var scheduler = new AutoRestartScheduler();
        Assert.True(scheduler.TryScheduleRetry(1_000, "system-resume", out _, out _));
        Assert.True(scheduler.HasPending);
        Assert.Equal(1, scheduler.RetryCount);

        scheduler.ClearPending();
        Assert.False(scheduler.HasPending);
        Assert.Equal(0, scheduler.RetryCount);
    }

    [Fact]
    public void Constructor_ClampsExtremeParametersAndCooldownWithinMaxDeferral()
    {
        var scheduler = new AutoRestartScheduler(
            normalDebounceMs: 1_000,
            postResumeWindowMs: long.MaxValue,
            postResumeDebounceMs: long.MaxValue,
            cooldownMs: 100_000,
            maxDeferralMs: 5_000,
            retryDelayMs: long.MaxValue,
            maxRetryCount: 99);

        var scheduled = scheduler.Schedule(10_000, "system-resume", isSystemResume: true);
        Assert.Equal(AutoRestartScheduler.MaxConfiguredMs, scheduled.DelayMs);
        Assert.True(scheduled.ScheduledAtTickMs > 10_000);

        // Cooldown is clamped to maxDeferralMs (which was clamped up to postResumeDebounceMs = MaxConfiguredMs).
        scheduler.RecordEngineRestarted(20_000, clearPending: true);
        Assert.True(scheduler.TryScheduleRetry(20_000, "system-resume", out var retryDelay, out _));
        Assert.Equal(AutoRestartScheduler.MaxConfiguredMs, retryDelay);
    }

    [Fact]
    public void NormalEventAfterPostResumeWindow_NeverPullsPendingTargetEarlier()
    {
        var scheduler = new AutoRestartScheduler();

        // Resume at t=0 sets post-resume window [0, 30_000).
        scheduler.RecordSystemResume(0);
        // Schedule at t=29_000 (inside window) queues target at t=41_000.
        var inside = scheduler.Schedule(29_000, "reconnect-in-window");
        Assert.True(inside.UsedPostResumeDelay);
        Assert.Equal(41_000, inside.ScheduledAtTickMs);

        // Event at t=31_000 (outside window, normal 2.5s debounce -> 33_500) must not pull earlier than 41_000.
        var outside = scheduler.Schedule(31_000, "display-wake-after-window");
        Assert.False(outside.UsedPostResumeDelay);
        Assert.Equal(41_000, outside.ScheduledAtTickMs);

        Assert.False(scheduler.TryConsumeDue(40_999, out _, out _));
        Assert.True(scheduler.TryConsumeDue(41_000, out var reason, out _));
        Assert.Equal("display-wake-after-window", reason);
    }
}
