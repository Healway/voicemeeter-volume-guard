using System.Text;
using System.Text.Json;
using VoicemeeterVolumeGuard.Core.Audio;

namespace VoicemeeterVolumeGuard.Core.Config;

public static class LegacySettingsMigrator
{
    public static GuardConfig MigrateFromFile(
        string legacySettingsPath,
        GuardConfig? baseConfig = null,
        bool preserveLegacyCrackleToggle = false)
    {
        var json = File.ReadAllText(legacySettingsPath, Encoding.UTF8);
        return MigrateFromJson(json, baseConfig, preserveLegacyCrackleToggle);
    }

    public static GuardConfig MigrateFromJson(
        string json,
        GuardConfig? baseConfig = null,
        bool preserveLegacyCrackleToggle = false)
    {
        var config = baseConfig?.Clone() ?? new GuardConfig();

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Legacy settings JSON root must be an object.");
        }

        // First read top-level fields.
        if (TryGetDouble(root, "gain_min", out var gainMin)) config.GainMinDb = gainMin;
        if (TryGetDouble(root, "gain_max", out var gainMax)) config.GainMaxDb = gainMax;
        if (TryGetInt(root, "initial_volume", out var initialVol)) config.InitialVolumePercent = initialVol;
        if (TryGetBool(root, "sync_mute", out var syncMute)) config.SyncMute = syncMute;
        if (TryGetBool(root, "limit_db_gain_to_0", out var limit0)) config.LimitDbGainTo0 = limit0;
        if (TryGetBool(root, "remember_volume", out var remember)) config.RememberVolume = remember;

        if (root.TryGetProperty("audiodg", out var audiodgEl) &&
            audiodgEl.ValueKind == JsonValueKind.Object)
        {
            if (TryGetLong(audiodgEl, "affinity", out var legacyMask))
            {
                config.AudiodgCpuCoreIndex = AudiodgAffinityHelper.CoreIndexFromLegacyMask(legacyMask, config.AudiodgCpuCoreIndex);
            }
            if (TryGetInt(audiodgEl, "priority", out var legacyPriority) && legacyPriority > 0)
            {
                config.AudiodgHighPriority = legacyPriority >= 128;
            }
        }

        if (root.TryGetProperty("device_blacklist", out var blacklistEl) &&
            blacklistEl.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in blacklistEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        list.Add(s.Trim());
                    }
                }
            }
            config.DeviceBlacklist = list;
        }

        // Legacy VMWV stores authoritative overrides in toggles[]; last occurrence wins.
        var strips = new HashSet<int>();
        var buses = new HashSet<int>();
        var sawStripOrBusToggle = false;
        bool? restartOnDeviceChange = null;
        bool? restartOnAnyDeviceChange = null;

        if (root.TryGetProperty("toggles", out var togglesEl) &&
            togglesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var toggle in togglesEl.EnumerateArray())
            {
                if (toggle.ValueKind != JsonValueKind.Object) continue;
                if (!toggle.TryGetProperty("setting", out var settingEl) || settingEl.ValueKind != JsonValueKind.String) continue;
                if (!TryGetBool(toggle, "value", out var value)) continue;

                var setting = settingEl.GetString() ?? string.Empty;
                if (setting.StartsWith("Strip_", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(setting["Strip_".Length..], out var stripIdx) &&
                    stripIdx is >= 0 and <= 7)
                {
                    sawStripOrBusToggle = true;
                    if (value) strips.Add(stripIdx);
                    else strips.Remove(stripIdx);
                    continue;
                }

                if (setting.StartsWith("Bus_", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(setting["Bus_".Length..], out var busIdx) &&
                    busIdx is >= 0 and <= 7)
                {
                    sawStripOrBusToggle = true;
                    if (value) buses.Add(busIdx);
                    else buses.Remove(busIdx);
                    continue;
                }

                switch (setting.ToLowerInvariant())
                {
                    case "sync_mute":
                        config.SyncMute = value;
                        break;
                    case "remember_volume":
                        config.RememberVolume = value;
                        break;
                    case "limit_db_gain_to_0":
                        config.LimitDbGainTo0 = value;
                        break;
                    case "linear_volume_scale":
                        config.LinearVolumeScale = value;
                        break;
                    case "apply_volume_fix":
                        config.EnableSpikeGuard = value;
                        break;
                    case "apply_crackle_fix":
                        if (preserveLegacyCrackleToggle)
                        {
                            config.EnableAudiodgCrackleFix = value;
                        }
                        break;
                    case "restart_audio_engine_on_app_launch":
                        config.RestartAudioEngineOnAppLaunch = value;
                        break;
                    case "restart_audio_engine_on_resume":
                        config.RestartAudioEngineOnResume = value;
                        break;
                    case "restart_audio_engine_on_device_change":
                        restartOnDeviceChange = value;
                        break;
                    case "restart_audio_engine_on_any_device_change":
                        restartOnAnyDeviceChange = value;
                        break;
                }
            }
        }

        if (restartOnDeviceChange.HasValue || restartOnAnyDeviceChange.HasValue)
        {
            config.RestartAudioEngineOnDeviceChange = (restartOnDeviceChange ?? false) || (restartOnAnyDeviceChange ?? false);
        }

        if (sawStripOrBusToggle)
        {
            config.SyncedStrips = strips.OrderBy(i => i).ToList();
            config.SyncedBuses = buses.OrderBy(i => i).ToList();
        }

        config.Normalize();
        return config;
    }

    private static bool TryGetBool(JsonElement obj, string propName, out bool result)
    {
        result = false;
        if (!obj.TryGetProperty(propName, out var el)) return false;
        if (el.ValueKind == JsonValueKind.True)
        {
            result = true;
            return true;
        }
        if (el.ValueKind == JsonValueKind.False)
        {
            result = false;
            return true;
        }
        return false;
    }

    private static bool TryGetInt(JsonElement obj, string propName, out int result)
    {
        result = 0;
        if (!obj.TryGetProperty(propName, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out result)) return true;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && double.IsFinite(d))
        {
            var rounded = Math.Round(d);
            if (rounded is >= int.MinValue and <= int.MaxValue)
            {
                result = (int)rounded;
                return true;
            }
        }
        return false;
    }

    private static bool TryGetLong(JsonElement obj, string propName, out long result)
    {
        result = 0;
        if (!obj.TryGetProperty(propName, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out result)) return true;
        return false;
    }

    private static bool TryGetDouble(JsonElement obj, string propName, out double result)
    {
        result = 0;
        if (!obj.TryGetProperty(propName, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && double.IsFinite(d))
        {
            result = d;
            return true;
        }
        return false;
    }
}
