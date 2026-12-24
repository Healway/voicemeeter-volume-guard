using VoicemeeterVolumeGuard.Core.Config;

namespace VoicemeeterVolumeGuard.Core.Audio;

public static class DeviceFilter
{
    public static bool ShouldGuardDevice(string? deviceName, GuardConfig config)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        foreach (var blocked in config.DeviceBlacklist)
        {
            if (string.IsNullOrWhiteSpace(blocked)) continue;
            var token = blocked.Trim();
            if (string.Equals(deviceName.Trim(), token, StringComparison.OrdinalIgnoreCase) ||
                deviceName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var validWhitelist = config.DeviceWhitelistKeywords
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToList();

        if (validWhitelist.Count > 0)
        {
            foreach (var keyword in validWhitelist)
            {
                if (deviceName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        return true;
    }
}
