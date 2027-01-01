using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using VoicemeeterVolumeGuard.Core.Logging;
using Xunit;

namespace VoicemeeterVolumeGuard.Tests;

public sealed class ConfigAndAudioTests
{
    [Fact]
    public void LegacyMigrator_TogglesOverrideTopLevelFields()
    {
        const string legacyJson = """
        {
          "gain_min": -60,
          "gain_max": 12,
          "remember_volume": false,
          "sync_mute": false,
          "limit_db_gain_to_0": true,
          "initial_volume": 34,
          "device_blacklist": ["Microsoft Streaming Service Proxy", "Volume", "Xvd"],
          "toggles": [
            { "setting": "Strip_0", "value": false },
            { "setting": "Bus_0", "value": false },
            { "setting": "remember_volume", "value": true },
            { "setting": "sync_mute", "value": true },
            { "setting": "limit_db_gain_to_0", "value": false },
            { "setting": "linear_volume_scale", "value": false },
            { "setting": "apply_volume_fix", "value": true },
            { "setting": "restart_audio_engine_on_app_launch", "value": true },
            { "setting": "restart_audio_engine_on_resume", "value": false }
          ]
        }
        """;

        var migrated = LegacySettingsMigrator.MigrateFromJson(legacyJson);

        Assert.Equal(34, migrated.InitialVolumePercent);
        Assert.True(migrated.RememberVolume);
        Assert.True(migrated.SyncMute);
        Assert.False(migrated.LimitDbGainTo0);
        Assert.False(migrated.LinearVolumeScale);
        Assert.True(migrated.EnableSpikeGuard);
        Assert.True(migrated.RestartAudioEngineOnAppLaunch);
        Assert.False(migrated.RestartAudioEngineOnResume);
        Assert.Empty(migrated.SyncedStrips);
        Assert.Empty(migrated.SyncedBuses);
        Assert.False(migrated.HasFaderSyncTargets);
        Assert.Contains("Xvd", migrated.DeviceBlacklist);
    }

    [Fact]
    public void LegacyMigrator_LastToggleWinsAndOverflowIntIsIgnored()
    {
        const string legacyJson = """
        {
          "initial_volume": 99999999999999999999,
          "toggles": [
            { "setting": "Strip_0", "value": true },
            { "setting": "Strip_0", "value": false },
            { "setting": "Strip_3", "value": true },
            { "setting": "Bus_1", "value": true },
            { "setting": "Bus_1", "value": false },
            { "setting": "Bus_9", "value": true }
          ]
        }
        """;

        var migrated = LegacySettingsMigrator.MigrateFromJson(legacyJson);

        Assert.Equal(40, migrated.InitialVolumePercent);
        Assert.Equal([3], migrated.SyncedStrips);
        Assert.Empty(migrated.SyncedBuses);
        Assert.True(migrated.HasFaderSyncTargets);
    }

    [Fact]
    public void DeviceFilter_RespectsBlacklistWhitelistAndBlankEntries()
    {
        var cfg = new GuardConfig
        {
            DeviceBlacklist = ["Microsoft Streaming Service Proxy", "Xvd"],
            DeviceWhitelistKeywords = ["   ", ""]
        };

        // Blank-only whitelist entries must not exclude all devices.
        Assert.True(DeviceFilter.ShouldGuardDevice("VoiceMeeter Input (VB-Audio Voicemeeter VAIO)", cfg));
        Assert.False(DeviceFilter.ShouldGuardDevice("Microsoft Streaming Service Proxy", cfg));
        Assert.False(DeviceFilter.ShouldGuardDevice("Xvd Audio", cfg));
        Assert.False(DeviceFilter.ShouldGuardDevice(null, cfg));

        // Blacklist still wins even if device matches whitelist.
        cfg.DeviceWhitelistKeywords = ["Voicemeeter", "Xvd"];
        Assert.True(DeviceFilter.ShouldGuardDevice("VoiceMeeter Input (VB-Audio Voicemeeter VAIO)", cfg));
        Assert.False(DeviceFilter.ShouldGuardDevice("Generic Remote Audio", cfg));
        Assert.False(DeviceFilter.ShouldGuardDevice("Xvd Audio", cfg));
    }

    [Fact]
    public void VolumeCurve_HandlesLinearLogarithmicInvertedBoundsAndZeroDbLimit()
    {
        Assert.Equal(-60.0, VolumeCurve.PercentToGainDb(0, -60, 12, false, false));
        Assert.Equal(12.0, VolumeCurve.PercentToGainDb(100, -60, 12, false, false));
        Assert.Equal(0.0, VolumeCurve.PercentToGainDb(100, -60, 12, true, false));

        Assert.Equal(-24.0, VolumeCurve.PercentToGainDb(50, -60, 12, false, true));
        Assert.Equal(-6.0, VolumeCurve.PercentToGainDb(50, -60, 12, false, false));
        Assert.Equal(-30.0, VolumeCurve.PercentToGainDb(50, -60, 12, true, true));

        // Inverted bounds swap cleanly first and never produce NaN or violate 0 dB cap.
        Assert.Equal(-5.0, VolumeCurve.PercentToGainDb(50, 10, -20, true, false));
        Assert.Equal(0.0, VolumeCurve.PercentToGainDb(50, 5, 10, true, false));
    }

    [Fact]
    public void ConfigStore_RecoversFromCorruptConfigAndStateAndSupportsRoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "vmvg-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var cfgPath = Path.Combine(tempDir, "config.json");
            var statePath = Path.Combine(tempDir, "state.json");
            File.WriteAllText(cfgPath, "{ broken json");
            File.WriteAllText(statePath, "{ broken state");

            var store = new ConfigStore(cfgPath, statePath);
            string? warning = null;
            var recovered = store.LoadConfig(msg => warning = msg);

            Assert.NotNull(warning);
            Assert.True(recovered.EnableSpikeGuard);
            Assert.Single(Directory.GetFiles(tempDir, "config.json.corrupt.*.bak"));

            var recoveredState = store.LoadState(34);
            Assert.Equal(34, recoveredState.LastSafeVolumePercent);

            recovered.InitialVolumePercent = 34;
            store.SaveConfig(recovered);
            var reloaded = store.LoadConfig();
            Assert.Equal(34, reloaded.InitialVolumePercent);

            store.SaveState(new GuardState { LastSafeVolumePercent = 42 });
            var state = store.LoadState(34);
            Assert.Equal(42, state.LastSafeVolumePercent);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AudiodgAffinityHelper_HandlesSingleCore28CoreAnd64CoreMasks()
    {
        Assert.Equal((nint)0x1, AudiodgAffinityHelper.CalculateSingleCoreMask(1, processorCount: 1));
        Assert.Equal((nint)0x2, AudiodgAffinityHelper.CalculateSingleCoreMask(2, processorCount: 2));
        Assert.Equal((nint)0x4, AudiodgAffinityHelper.CalculateSingleCoreMask(2, processorCount: 28));
        Assert.Equal((nint)(1L << 27), AudiodgAffinityHelper.CalculateSingleCoreMask(99, processorCount: 28));
        Assert.Equal(unchecked((nint)long.MinValue), AudiodgAffinityHelper.CalculateSingleCoreMask(63, processorCount: 64));

        Assert.Equal((nint)0x1, AudiodgAffinityHelper.CalculateAllCoresMask(1));
        Assert.Equal((nint)((1L << 28) - 1L), AudiodgAffinityHelper.CalculateAllCoresMask(28));
        Assert.Equal(unchecked((nint)(-1L)), AudiodgAffinityHelper.CalculateAllCoresMask(64));

        Assert.Equal(1, AudiodgAffinityHelper.CoreIndexFromLegacyMask(2));
        Assert.Equal(0, AudiodgAffinityHelper.CoreIndexFromLegacyMask(1));
        Assert.Equal(63, AudiodgAffinityHelper.CoreIndexFromLegacyMask(long.MinValue));
        Assert.Equal(2, AudiodgAffinityHelper.CoreIndexFromLegacyMask(0));
        Assert.Equal(1, AudiodgAffinityHelper.CoreIndexFromLegacyMask(0, defaultCoreIndex: 1));
    }

    [Fact]
    public void LegacyMigrator_ImportsAudiodgSettingsAndRespectsCrackleToggleMode()
    {
        const string legacyJson = """
        {
          "audiodg": {
            "priority": 128,
            "affinity": 2
          },
          "toggles": [
            { "setting": "apply_crackle_fix", "value": false }
          ]
        }
        """;

        var defaultUpgrade = LegacySettingsMigrator.MigrateFromJson(legacyJson);
        Assert.True(defaultUpgrade.EnableAudiodgCrackleFix);
        Assert.Equal(1, defaultUpgrade.AudiodgCpuCoreIndex);
        Assert.True(defaultUpgrade.AudiodgHighPriority);

        var strictLegacy = LegacySettingsMigrator.MigrateFromJson(legacyJson, preserveLegacyCrackleToggle: true);
        Assert.False(strictLegacy.EnableAudiodgCrackleFix);
        Assert.Equal(1, strictLegacy.AudiodgCpuCoreIndex);
        Assert.True(strictLegacy.AudiodgHighPriority);
    }

    [Fact]
    public void GuardConfig_DefaultsRestoreVolumeOnStartupAndNormalizesLanguage()
    {
        var cfg = new GuardConfig();
        Assert.True(cfg.RememberVolume);
        Assert.True(cfg.ApplyInitialVolumeOnStartup);
        Assert.True(cfg.RestartAudioEngineOnResume);
        Assert.Equal("auto", cfg.Language);

        cfg.Language = "zh";
        cfg.Normalize();
        Assert.Equal("zh-CN", cfg.Language);

        cfg.Language = "EN-gb";
        cfg.Normalize();
        Assert.Equal("en-US", cfg.Language);

        cfg.Language = "fr-FR";
        cfg.Normalize();
        Assert.Equal("auto", cfg.Language);

        var cloned = cfg.Clone();
        Assert.Equal(cfg.Language, cloned.Language);
        Assert.Equal(cfg.ApplyInitialVolumeOnStartup, cloned.ApplyInitialVolumeOnStartup);
        Assert.True(cfg.RestartAudioEngineOnDisplayWake);
        Assert.True(cfg.RestartAudioEngineOnAudioDeviceReconnect);
        Assert.Equal(cfg.RestartAudioEngineOnDisplayWake, cloned.RestartAudioEngineOnDisplayWake);
        Assert.Equal(cfg.RestartAudioEngineOnAudioDeviceReconnect, cloned.RestartAudioEngineOnAudioDeviceReconnect);

        Assert.True(cfg.GuardOutputEndpointsAgainstMute);
        Assert.Empty(cfg.OutputEndpointMuteGuardKeywords);
        cfg.OutputEndpointMuteGuardKeywords = ["  Display Audio  ", "", "display audio", "Reference DAC"];
        cfg.Normalize();
        Assert.Equal(["Display Audio", "Reference DAC"], cfg.OutputEndpointMuteGuardKeywords);
        var clonedWithKeywords = cfg.Clone();
        clonedWithKeywords.OutputEndpointMuteGuardKeywords.Add("Extra");
        Assert.Equal(2, cfg.OutputEndpointMuteGuardKeywords.Count);
        Assert.Equal(cfg.GuardOutputEndpointsAgainstMute, clonedWithKeywords.GuardOutputEndpointsAgainstMute);
    }

    [Fact]
    public void SpikeLogAggregator_AggregatesRepeatsAndFlushesSummaries()
    {
        var agg = new SpikeLogAggregator(windowSeconds: 60);

        var (s1, m1) = agg.Record("k1", "Spike 24% -> 100%", 0);
        Assert.Null(s1);
        Assert.Equal("Spike 24% -> 100%", m1);

        var (s2, m2) = agg.Record("k1", "Spike 24% -> 100%", 5_000);
        Assert.Null(s2);
        Assert.Null(m2);

        var (s3, m3) = agg.Record("k1", "Spike 24% -> 100%", 10_000);
        Assert.Null(s3);
        Assert.Null(m3);

        // Before 60s window expires, non-forced flush returns null.
        Assert.Null(agg.FlushIfDue(30_000, force: false));

        // After 60s window expires, next identical record emits summary + current message.
        var (s4, m4) = agg.Record("k1", "Spike 24% -> 100%", 61_000);
        Assert.NotNull(s4);
        Assert.Contains("repeated 2 more times", s4);
        Assert.Equal("Spike 24% -> 100%", m4);

        // Key change immediately flushes previous key's pending summary.
        var _ = agg.Record("k1", "Spike 24% -> 100%", 65_000);
        var (s5, m5) = agg.Record("k2", "Spike 40% -> 100%", 66_000);
        Assert.NotNull(s5);
        Assert.Contains("repeated 1 more times", s5);
        Assert.Equal("Spike 40% -> 100%", m5);

        // Force flush on shutdown emits remaining count.
        _ = agg.Record("k2", "Spike 40% -> 100%", 70_000);
        var finalSummary = agg.FlushIfDue(71_000, force: true);
        Assert.NotNull(finalSummary);
        Assert.Contains("repeated 1 more times", finalSummary);
        Assert.Null(agg.FlushIfDue(72_000, force: true));
    }
}
