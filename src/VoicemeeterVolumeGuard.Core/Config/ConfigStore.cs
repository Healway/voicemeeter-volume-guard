using System.Text;
using System.Text.Json;

namespace VoicemeeterVolumeGuard.Core.Config;

public sealed class ConfigStore
{
    public const string AppFolderName = "VoicemeeterVolumeGuard";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _ioLock = new();

    public string ConfigPath { get; }
    public string StatePath { get; }
    public string ConfigDirectory => Path.GetDirectoryName(ConfigPath) ?? AppContext.BaseDirectory;

    public ConfigStore(string? configPath = null, string? statePath = null)
    {
        var defaultConfigDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppFolderName);

        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(defaultConfigDir, "config.json")
            : Path.GetFullPath(configPath);

        var configDir = Path.GetDirectoryName(ConfigPath) ?? defaultConfigDir;
        StatePath = string.IsNullOrWhiteSpace(statePath)
            ? Path.Combine(configDir, "state.json")
            : Path.GetFullPath(statePath);
    }

    public static string GetDefaultLogDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppFolderName,
            "logs");
    }

    public GuardConfig LoadConfig(Action<string>? onWarning = null, GuardConfig? fallbackConfig = null)
    {
        lock (_ioLock)
        {
            CleanupOrphanTempFiles(ConfigDirectory);

            if (!File.Exists(ConfigPath))
            {
                var created = fallbackConfig?.Clone() ?? new GuardConfig();
                created.Normalize();
                try
                {
                    SaveConfigInternal(created);
                }
                catch (Exception ex)
                {
                    onWarning?.Invoke($"Failed to create initial config.json: {ex.Message}");
                }
                return created;
            }

            try
            {
                var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var config = JsonSerializer.Deserialize<GuardConfig>(json, JsonOptions);
                if (config is null)
                {
                    throw new JsonException("config.json deserialized to null.");
                }
                config.Normalize();
                return config;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                var backupPath = TryBackupCorruptFile(ConfigPath);
                var backupHint = backupPath is not null ? $" Backed up corrupt file to {backupPath}." : string.Empty;
                onWarning?.Invoke($"Failed to load config.json ({ex.GetType().Name}: {ex.Message}).{backupHint} Falling back to safe config.");

                var fallback = fallbackConfig?.Clone() ?? new GuardConfig();
                fallback.Normalize();
                if (fallbackConfig is null && backupPath is not null)
                {
                    try { SaveConfigInternal(fallback); } catch { }
                }
                return fallback;
            }
        }
    }

    public void SaveConfig(GuardConfig config)
    {
        lock (_ioLock)
        {
            SaveConfigInternal(config);
        }
    }

    public GuardState LoadState(int fallbackPercent)
    {
        lock (_ioLock)
        {
            if (!File.Exists(StatePath))
            {
                return new GuardState
                {
                    LastSafeVolumePercent = Math.Clamp(fallbackPercent, 0, 100),
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };
            }

            try
            {
                var json = File.ReadAllText(StatePath, Encoding.UTF8);
                var state = JsonSerializer.Deserialize<GuardState>(json, JsonOptions) ?? new GuardState();
                state.Normalize(fallbackPercent);
                return state;
            }
            catch
            {
                return new GuardState
                {
                    LastSafeVolumePercent = Math.Clamp(fallbackPercent, 0, 100),
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };
            }
        }
    }

    public void SaveState(GuardState state)
    {
        lock (_ioLock)
        {
            state.UpdatedAtUtc = DateTimeOffset.UtcNow;
            WriteAtomic(StatePath, JsonSerializer.Serialize(state, JsonOptions));
        }
    }

    private void SaveConfigInternal(GuardConfig config)
    {
        config.Normalize();
        WriteAtomic(ConfigPath, JsonSerializer.Serialize(config, JsonOptions));
    }

    public static void WriteAtomic(string destinationPath, string content)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(content + Environment.NewLine);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    private static string? TryBackupCorruptFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var backup = $"{path}.corrupt.{DateTime.Now:yyyyMMddHHmmss}.bak";
            File.Copy(path, backup, overwrite: true);
            return backup;
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupOrphanTempFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var patterns = new[] { "config.json.*.tmp", "state.json.*.tmp" };
            foreach (var pattern in patterns)
            {
                foreach (var file in Directory.GetFiles(directory, pattern))
                {
                    try
                    {
                        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(file);
                        if (age > TimeSpan.FromMinutes(5))
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // Ignore in-use temp files.
                    }
                }
            }
        }
        catch
        {
            // Ignore directory enumeration failures.
        }
    }
}
