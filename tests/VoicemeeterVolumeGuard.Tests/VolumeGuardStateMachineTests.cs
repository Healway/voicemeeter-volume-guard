using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using VoicemeeterVolumeGuard.Core.StateMachine;
using Xunit;

namespace VoicemeeterVolumeGuard.Tests;

public sealed class VolumeGuardStateMachineTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);

    private static GuardConfig DefaultConfig() => new()
    {
        EnableSpikeGuard = true,
        SpikeThresholdPercent = 98,
        StepJumpThresholdPercent = 20,
        LargeJumpThresholdPercent = 35,
        LargeJumpFloorPercent = 80,
        EnableHardCeiling = true,
        HardCeilingPercent = 80,
        InitialVolumePercent = 40,
        RememberVolume = true,
        StartupGraceSeconds = 10,
        DeviceChangeGraceSeconds = 8,
        ResumeGraceSeconds = 10,
        BackoffWindowSeconds = 5,
        BackoffMaxRevertsInWindow = 10,
        BackoffThrottleMs = 80,
        RestartAudioEngineOnAppLaunch = true,
        RestartAudioEngineOnResume = false
    };

    [Fact]
    public void InstantSpikeFrom34To100_RevertsWithoutOverwritingMemory()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 34);

        var decision = sm.OnVolumeNotification(100, false, Guid.Empty, BaseTime);

        Assert.False(decision.Ignored);
        Assert.True(decision.BlockedSpike);
        Assert.Equal(34, decision.RevertToPercent);
        Assert.Null(decision.PersistVolumePercent);
        Assert.Equal(34, sm.LastSafeVolumePercent);
        Assert.Equal(1, sm.BlockedSpikeCount);
    }

    [Fact]
    public void GradualUserStepChanges_AreAllowedAndPersisted()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 34);

        for (var v = 36; v <= 78; v += 2)
        {
            var d = sm.OnVolumeNotification(v, false, Guid.Empty, BaseTime.AddSeconds(v));
            Assert.False(d.Ignored);
            Assert.False(d.BlockedSpike);
            Assert.Null(d.RevertToPercent);
            Assert.Equal(v, d.PersistVolumePercent);
            Assert.Equal(v, sm.LastSafeVolumePercent);
        }
    }

    [Fact]
    public void HardCeiling_ClampsSlowIncreaseAndPersistsClampedMemoryOnRelock()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 78);

        // Gradual step past ceiling (80%) is clamped.
        var clamped = sm.OnVolumeNotification(82, false, Guid.Empty, BaseTime);
        Assert.Equal(80, clamped.RevertToPercent);
        Assert.Equal(80, sm.LastSafeVolumePercent);
        Assert.Equal(80, clamped.PersistVolumePercent);

        // Temporary unlock allows reaching 96% gradually.
        Assert.Null(sm.SetCeilingTemporarilyUnlocked(true));
        for (var v = 84; v <= 96; v += 4)
        {
            var d = sm.OnVolumeNotification(v, false, Guid.Empty, BaseTime.AddSeconds(v));
            Assert.Null(d.RevertToPercent);
            Assert.Equal(v, sm.LastSafeVolumePercent);
        }

        // Re-locking immediately clamps safe memory to ceiling and asks to persist it.
        var persist = sm.SetCeilingTemporarilyUnlocked(false);
        Assert.Equal(80, persist);
        Assert.Equal(80, sm.LastSafeVolumePercent);

        var relocked = sm.OnVolumeNotification(90, false, Guid.Empty, BaseTime.AddSeconds(200));
        Assert.Equal(80, relocked.RevertToPercent);
        Assert.Equal(80, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void HardCeilingDisabled_AllowsGradualClimbTo100()
    {
        var cfg = DefaultConfig();
        cfg.EnableHardCeiling = false;
        var sm = new VolumeGuardStateMachine(cfg, initialSafeVolumePercent: 75);

        for (var v = 80; v <= 100; v += 5)
        {
            var d = sm.OnVolumeNotification(v, false, Guid.Empty, BaseTime.AddSeconds(v));
            Assert.Null(d.RevertToPercent);
            Assert.Equal(v, sm.LastSafeVolumePercent);
        }
    }

    [Fact]
    public void InitialSafeVolumeAboveCeiling_IsClampedOnConstruct()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 95);
        Assert.Equal(80, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void ApplyInitialVolumeOnStartup_RevertsEvenSmallDriftToRememberedValue()
    {
        var cfg = new GuardConfig();
        Assert.True(cfg.ApplyInitialVolumeOnStartup);
        var sm = new VolumeGuardStateMachine(cfg, initialSafeVolumePercent: 34);

        // Even a small +16% drift (< 20% step threshold) must restore to 34% on startup.
        var startup = sm.OnStartupReady(50, false, BaseTime);
        Assert.Equal(34, startup.RevertToPercent);
        Assert.True(startup.RestartAudioEngine);
        Assert.Equal(34, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void UpdateConfig_LoweringCeilingClampsSafeMemoryAndReturnsPersist()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 75);
        var updated = DefaultConfig();
        updated.HardCeilingPercent = 60;

        var persist = sm.UpdateConfig(updated);

        Assert.Equal(60, persist);
        Assert.Equal(60, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void GraceWindow_BlocksMediumJumpOnResumeAndDeviceChange()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 34);

        var resume = sm.OnSystemResume(34, false, BaseTime);
        Assert.Null(resume.RevertToPercent);
        Assert.False(resume.RestartAudioEngine);

        // +26% jump during resume grace window is blocked even though target (60%) < spike threshold.
        var blocked = sm.OnVolumeNotification(60, false, Guid.Empty, BaseTime.AddSeconds(3));
        Assert.True(blocked.BlockedSpike);
        Assert.Equal(34, blocked.RevertToPercent);
        Assert.Equal(34, sm.LastSafeVolumePercent);

        // Device change resets grace window and blocks initial 100% spike.
        var devChange = sm.OnDeviceChanged("Virtual Audio", 100, false, BaseTime.AddSeconds(30));
        Assert.True(devChange.BlockedSpike);
        Assert.Equal(34, devChange.RevertToPercent);
        Assert.Equal(34, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void SelfEventContext_IsIgnoredToPreventEchoLoop()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 34);

        var d = sm.OnVolumeNotification(100, false, VolumeGuardStateMachine.SelfEventContext, BaseTime);

        Assert.True(d.Ignored);
        Assert.Null(d.RevertToPercent);
        Assert.Equal(0, sm.BlockedSpikeCount);
        Assert.Equal(34, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void HighFrequencySpikeStorm_ActivatesBackoffThrottleAndRecovers()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 34);

        GuardDecision? last = null;
        for (var i = 0; i < 13; i++)
        {
            last = sm.OnVolumeNotification(100, false, Guid.Empty, BaseTime.AddMilliseconds(i * 100));
            Assert.Equal(34, last.RevertToPercent);
        }

        Assert.NotNull(last);
        Assert.Equal(80, last!.ThrottledDelayMs);
        Assert.Equal(34, sm.LastSafeVolumePercent);

        // After window expires, backoff clears.
        var after = sm.OnVolumeNotification(100, false, Guid.Empty, BaseTime.AddSeconds(10));
        Assert.Equal(0, after.ThrottledDelayMs);
        Assert.Contains("BACKOFF recovered", after.LogMessage);
    }

    [Fact]
    public void StartupReady_HonorsRestartFlagAndBlocksInitialSpike()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), initialSafeVolumePercent: 34);

        var startup = sm.OnStartupReady(100, false, BaseTime);

        Assert.True(startup.RestartAudioEngine);
        Assert.True(startup.BlockedSpike);
        Assert.Equal(34, startup.RevertToPercent);
        Assert.Equal(34, sm.LastSafeVolumePercent);
    }

    [Fact]
    public void ZeroFaderMode_DoesNotRequestVoicemeeterFaderSync()
    {
        var cfg = DefaultConfig();
        cfg.SyncedStrips = [];
        cfg.SyncedBuses = [];
        var sm = new VolumeGuardStateMachine(cfg, 34);

        var d = sm.OnVolumeNotification(36, false, Guid.Empty, BaseTime);

        Assert.False(d.SyncVoicemeeter);
    }

    [Fact]
    public void PausedState_IgnoresVolumeChanges()
    {
        var sm = new VolumeGuardStateMachine(DefaultConfig(), 34);
        sm.SetPaused(true);

        var d = sm.OnVolumeNotification(100, false, Guid.Empty, BaseTime);

        Assert.True(d.Ignored);
        Assert.Equal(34, sm.LastSafeVolumePercent);
    }
}
