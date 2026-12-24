namespace VoicemeeterVolumeGuard.Core.Config;

public sealed class GuardState
{
    public int LastSafeVolumePercent { get; set; } = 40;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public void Normalize(int fallbackPercent)
    {
        LastSafeVolumePercent = LastSafeVolumePercent is >= 0 and <= 100
            ? LastSafeVolumePercent
            : Math.Clamp(fallbackPercent, 0, 100);
    }
}
