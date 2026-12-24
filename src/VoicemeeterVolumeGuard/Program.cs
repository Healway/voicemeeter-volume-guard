using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using VoicemeeterVolumeGuard.App;
using VoicemeeterVolumeGuard.Audio;
using VoicemeeterVolumeGuard.Core.Audio;
using VoicemeeterVolumeGuard.Core.Config;
using VoicemeeterVolumeGuard.Core.Logging;
using VoicemeeterVolumeGuard.Voicemeeter;

namespace VoicemeeterVolumeGuard;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\VoicemeeterVolumeGuard_SingleInstance";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private const int ATTACH_PARENT_PROCESS = -1;

    [STAThread]
    private static int Main(string[] args)
    {
        string? customConfigPath = null;
        string? migrateLegacyPath = null;
        var selfTest = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--self-test":
                    selfTest = true;
                    break;
                case "--config" when i + 1 < args.Length:
                    customConfigPath = args[++i];
                    break;
                case "--migrate-legacy" when i + 1 < args.Length:
                    migrateLegacyPath = args[++i];
                    break;
            }
        }

        var configStore = new ConfigStore(customConfigPath);
        var logPath = Path.Combine(ConfigStore.GetDefaultLogDirectory(), "guard.log");
        var logger = new RotatingFileLogger(logPath);

        if (!string.IsNullOrWhiteSpace(migrateLegacyPath))
        {
            EnsureConsoleForCli();
            return RunMigrateLegacy(migrateLegacyPath, configStore);
        }

        if (selfTest)
        {
            EnsureConsoleForCli();
            return RunSelfTest(configStore, logger);
        }

        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            logger.Info("Another instance of VoicemeeterVolumeGuard is already running; exiting.");
            return 0;
        }

        ApplicationConfiguration.Initialize();
        var engine = new GuardEngine(configStore, logger);
        Application.Run(new TrayApplicationContext(engine));
        return 0;
    }

    private static int RunMigrateLegacy(string legacyPath, ConfigStore store)
    {
        try
        {
            var baseConfig = File.Exists(store.ConfigPath)
                ? store.LoadConfig()
                : new GuardConfig();
            var migrated = LegacySettingsMigrator.MigrateFromFile(legacyPath, baseConfig);
            store.SaveConfig(migrated);

            var payload = new
            {
                ok = true,
                configPath = store.ConfigPath,
                initialVolumePercent = migrated.InitialVolumePercent,
                rememberVolume = migrated.RememberVolume,
                enableSpikeGuard = migrated.EnableSpikeGuard,
                enableHardCeiling = migrated.EnableHardCeiling,
                hardCeilingPercent = migrated.HardCeilingPercent,
                syncMute = migrated.SyncMute,
                restartAudioEngineOnAppLaunch = migrated.RestartAudioEngineOnAppLaunch,
                enableAudiodgCrackleFix = migrated.EnableAudiodgCrackleFix,
                audiodgCpuCoreIndex = migrated.AudiodgCpuCoreIndex,
                audiodgHighPriority = migrated.AudiodgHighPriority,
                syncedStrips = migrated.SyncedStrips,
                syncedBuses = migrated.SyncedBuses,
                deviceBlacklist = migrated.DeviceBlacklist
            };

            Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
            return 1;
        }
    }

    private static int RunSelfTest(ConfigStore store, RotatingFileLogger logger)
    {
        try
        {
            var config = File.Exists(store.ConfigPath)
                ? store.LoadConfig(msg => logger.Warn(msg))
                : new GuardConfig();

            EndpointSnapshot? audioSnap = null;
            string? dllPath = null;
            bool vmProcessRunning = false;
            bool vmConnected = false;
            int vmType = 0;
            Exception? threadError = null;

            var t = new Thread(() =>
            {
                try
                {
                    using var wasapi = new WasapiVolumeMonitor(logger, (_, _, _, _) => { }, _ => { });
                    audioSnap = wasapi.InitializeAndBindDefault();

                    vmProcessRunning = VoicemeeterRemoteClient.IsVoicemeeterProcessRunning();
                    dllPath = VoicemeeterRemoteClient.LocateRemoteDll();
                    using var vm = new VoicemeeterRemoteClient(logger);
                    vmConnected = vm.EnsureConnected();
                    vmType = vm.VoicemeeterType;
                }
                catch (Exception ex)
                {
                    threadError = ex;
                }
            })
            {
                IsBackground = true
            };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();

            if (!t.Join(TimeSpan.FromSeconds(10)))
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "Self-test MTA probe timed out after 10s." }));
                return 1;
            }

            if (threadError is not null)
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, error = threadError.Message }));
                return 1;
            }

            var audiodgState = AudiodgOptimizer.ProbeReadOnly(config);

            var payload = new
            {
                ok = true,
                version = UpdateChecker.GetCurrentVersionString(),
                configPath = store.ConfigPath,
                statePath = store.StatePath,
                logPath = logger.LogFilePath,
                defaultDeviceName = audioSnap?.DeviceName,
                defaultDeviceGuarded = audioSnap is not null && DeviceFilter.ShouldGuardDevice(audioSnap.DeviceName, config),
                currentVolumePercent = audioSnap is { VolumeReadSucceeded: true } ? audioSnap.VolumePercent : (int?)null,
                isMuted = audioSnap is { VolumeReadSucceeded: true } ? audioSnap.IsMuted : (bool?)null,
                voicemeeterProcessRunning = vmProcessRunning,
                voicemeeterDllPath = dllPath,
                voicemeeterConnected = vmConnected,
                voicemeeterType = vmType,
                enableAudiodgCrackleFix = config.EnableAudiodgCrackleFix,
                audiodgCpuCoreIndex = config.AudiodgCpuCoreIndex,
                audiodgState = audiodgState.ToString()
            };

            Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
            return 1;
        }
    }

    private static void EnsureConsoleForCli()
    {
        if (!Console.IsOutputRedirected)
        {
            _ = AttachConsole(ATTACH_PARENT_PROCESS);
        }
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch
        {
            // Ignore when stdout handle doesn't support encoding changes.
        }
    }
}
