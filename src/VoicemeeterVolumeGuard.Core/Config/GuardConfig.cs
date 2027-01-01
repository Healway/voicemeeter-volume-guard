namespace VoicemeeterVolumeGuard.Core.Config;

public sealed class GuardConfig
{
    public bool EnableSpikeGuard { get; set; } = true;
    public int SpikeThresholdPercent { get; set; } = 98;
    public int StepJumpThresholdPercent { get; set; } = 20;
    public int LargeJumpThresholdPercent { get; set; } = 35;
    public int LargeJumpFloorPercent { get; set; } = 80;

    public bool EnableHardCeiling { get; set; } = true;
    public int HardCeilingPercent { get; set; } = 80;

    public bool EnableAudiodgCrackleFix { get; set; } = true;
    public int AudiodgCpuCoreIndex { get; set; } = 2;
    public bool AudiodgHighPriority { get; set; } = true;

    public int InitialVolumePercent { get; set; } = 40;
    public bool RememberVolume { get; set; } = true;
    public bool ApplyInitialVolumeOnStartup { get; set; } = true;

    public string Language { get; set; } = "auto";

    public int StartupGraceSeconds { get; set; } = 10;
    public int DeviceChangeGraceSeconds { get; set; } = 8;
    public int ResumeGraceSeconds { get; set; } = 10;

    public int BackoffWindowSeconds { get; set; } = 5;
    public int BackoffMaxRevertsInWindow { get; set; } = 10;
    public int BackoffThrottleMs { get; set; } = 80;

    public bool RestartAudioEngineOnAppLaunch { get; set; } = true;
    public bool RestartAudioEngineOnResume { get; set; } = true;
    public bool RestartAudioEngineOnDeviceChange { get; set; } = false;
    public bool RestartAudioEngineOnDisplayWake { get; set; } = true;
    public bool RestartAudioEngineOnAudioDeviceReconnect { get; set; } = true;
    public bool GuardOutputEndpointsAgainstMute { get; set; } = true;
    public List<string> OutputEndpointMuteGuardKeywords { get; set; } = [];

    public int VoicemeeterWaitTimeoutSeconds { get; set; } = 60;
    public int StartupBufferSeconds { get; set; } = 3;
    public int HealthCheckIntervalSeconds { get; set; } = 8;

    public bool SyncMute { get; set; } = true;
    public bool LimitDbGainTo0 { get; set; } = false;
    public bool LinearVolumeScale { get; set; } = false;
    public double GainMinDb { get; set; } = -60.0;
    public double GainMaxDb { get; set; } = 12.0;

    public List<int> SyncedStrips { get; set; } = [];
    public List<int> SyncedBuses { get; set; } = [];

    public List<string> DeviceBlacklist { get; set; } =
    [
        "Microsoft Streaming Service Proxy",
        "Volume",
        "Xvd"
    ];

    public List<string> DeviceWhitelistKeywords { get; set; } = [];

    public string GitHubRepo { get; set; } = string.Empty;

    public void Normalize()
    {
        SpikeThresholdPercent = Math.Clamp(SpikeThresholdPercent, 50, 100);
        StepJumpThresholdPercent = Math.Clamp(StepJumpThresholdPercent, 5, 100);
        LargeJumpThresholdPercent = Math.Clamp(LargeJumpThresholdPercent, 10, 100);
        LargeJumpFloorPercent = Math.Clamp(LargeJumpFloorPercent, 50, 100);
        HardCeilingPercent = Math.Clamp(HardCeilingPercent, 10, 100);
        AudiodgCpuCoreIndex = Math.Clamp(AudiodgCpuCoreIndex, 0, 63);
        InitialVolumePercent = Math.Clamp(InitialVolumePercent, 0, 100);
        Language = NormalizeLanguage(Language);

        StartupGraceSeconds = Math.Clamp(StartupGraceSeconds, 0, 120);
        DeviceChangeGraceSeconds = Math.Clamp(DeviceChangeGraceSeconds, 0, 120);
        ResumeGraceSeconds = Math.Clamp(ResumeGraceSeconds, 0, 120);

        BackoffWindowSeconds = Math.Clamp(BackoffWindowSeconds, 1, 60);
        BackoffMaxRevertsInWindow = Math.Clamp(BackoffMaxRevertsInWindow, 2, 200);
        BackoffThrottleMs = Math.Clamp(BackoffThrottleMs, 0, 1000);

        VoicemeeterWaitTimeoutSeconds = Math.Clamp(VoicemeeterWaitTimeoutSeconds, 0, 300);
        StartupBufferSeconds = Math.Clamp(StartupBufferSeconds, 0, 60);
        HealthCheckIntervalSeconds = Math.Clamp(HealthCheckIntervalSeconds, 2, 120);

        if (double.IsNaN(GainMinDb) || double.IsInfinity(GainMinDb)) GainMinDb = -60.0;
        if (double.IsNaN(GainMaxDb) || double.IsInfinity(GainMaxDb)) GainMaxDb = 12.0;
        GainMinDb = Math.Clamp(GainMinDb, -80.0, 12.0);
        GainMaxDb = Math.Clamp(GainMaxDb, -80.0, 12.0);
        if (GainMaxDb < GainMinDb)
        {
            (GainMinDb, GainMaxDb) = (GainMaxDb, GainMinDb);
        }

        SyncedStrips = SanitizeIndices(SyncedStrips);
        SyncedBuses = SanitizeIndices(SyncedBuses);
        DeviceBlacklist = SanitizeStrings(DeviceBlacklist);
        DeviceWhitelistKeywords = SanitizeStrings(DeviceWhitelistKeywords);
        OutputEndpointMuteGuardKeywords = SanitizeStrings(OutputEndpointMuteGuardKeywords);
        GitHubRepo = (GitHubRepo ?? string.Empty).Trim();
    }

    public GuardConfig Clone()
    {
        return new GuardConfig
        {
            EnableSpikeGuard = EnableSpikeGuard,
            SpikeThresholdPercent = SpikeThresholdPercent,
            StepJumpThresholdPercent = StepJumpThresholdPercent,
            LargeJumpThresholdPercent = LargeJumpThresholdPercent,
            LargeJumpFloorPercent = LargeJumpFloorPercent,
            EnableHardCeiling = EnableHardCeiling,
            HardCeilingPercent = HardCeilingPercent,
            EnableAudiodgCrackleFix = EnableAudiodgCrackleFix,
            AudiodgCpuCoreIndex = AudiodgCpuCoreIndex,
            AudiodgHighPriority = AudiodgHighPriority,
            InitialVolumePercent = InitialVolumePercent,
            RememberVolume = RememberVolume,
            ApplyInitialVolumeOnStartup = ApplyInitialVolumeOnStartup,
            Language = Language,
            StartupGraceSeconds = StartupGraceSeconds,
            DeviceChangeGraceSeconds = DeviceChangeGraceSeconds,
            ResumeGraceSeconds = ResumeGraceSeconds,
            BackoffWindowSeconds = BackoffWindowSeconds,
            BackoffMaxRevertsInWindow = BackoffMaxRevertsInWindow,
            BackoffThrottleMs = BackoffThrottleMs,
            RestartAudioEngineOnAppLaunch = RestartAudioEngineOnAppLaunch,
            RestartAudioEngineOnResume = RestartAudioEngineOnResume,
            RestartAudioEngineOnDeviceChange = RestartAudioEngineOnDeviceChange,
            RestartAudioEngineOnDisplayWake = RestartAudioEngineOnDisplayWake,
            RestartAudioEngineOnAudioDeviceReconnect = RestartAudioEngineOnAudioDeviceReconnect,
            GuardOutputEndpointsAgainstMute = GuardOutputEndpointsAgainstMute,
            OutputEndpointMuteGuardKeywords = [.. OutputEndpointMuteGuardKeywords],
            VoicemeeterWaitTimeoutSeconds = VoicemeeterWaitTimeoutSeconds,
            StartupBufferSeconds = StartupBufferSeconds,
            HealthCheckIntervalSeconds = HealthCheckIntervalSeconds,
            SyncMute = SyncMute,
            LimitDbGainTo0 = LimitDbGainTo0,
            LinearVolumeScale = LinearVolumeScale,
            GainMinDb = GainMinDb,
            GainMaxDb = GainMaxDb,
            SyncedStrips = [.. SyncedStrips],
            SyncedBuses = [.. SyncedBuses],
            DeviceBlacklist = [.. DeviceBlacklist],
            DeviceWhitelistKeywords = [.. DeviceWhitelistKeywords],
            GitHubRepo = GitHubRepo
        };
    }

    public bool HasFaderSyncTargets => SyncedStrips.Count > 0 || SyncedBuses.Count > 0;

    public static string NormalizeLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "auto";
        var v = value.Trim().ToLowerInvariant();
        if (v is "zh" or "zh-cn" or "zh-hans" or "zh-sg") return "zh-CN";
        if (v is "en" or "en-us" or "en-gb") return "en-US";
        return "auto";
    }

    private static List<int> SanitizeIndices(List<int>? items)
    {
        if (items is null || items.Count == 0) return [];
        return items.Where(i => i is >= 0 and <= 7).Distinct().OrderBy(i => i).ToList();
    }

    private static List<string> SanitizeStrings(List<string>? items)
    {
        if (items is null || items.Count == 0) return [];
        return items
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
