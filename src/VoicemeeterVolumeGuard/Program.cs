using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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
    private const string ShowSettingsEventName = @"Local\VoicemeeterVolumeGuard_ShowSettings";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private const int ATTACH_PARENT_PROCESS = -1;

    [STAThread]
    private static int Main(string[] args)
    {
        string? customConfigPath = null;
        string? migrateLegacyPath = null;
        var selfTest = false;
        var silent = false;
        var openSettings = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--self-test":
                    selfTest = true;
                    break;
                case "--silent":
                    silent = true;
                    break;
                case "--settings":
                    openSettings = true;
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
            if (!silent)
            {
                TrySignalExistingInstanceToShowSettings();
            }
            return 0;
        }

        using var showEvent = CreateShowSettingsEvent(logger);
        using var stopWakeListener = new ManualResetEventSlim(false);

        ApplicationConfiguration.Initialize();
        var engine = new GuardEngine(configStore, logger);
        var tray = new TrayApplicationContext(engine);

        Thread? wakeThread = null;
        if (showEvent is not null)
        {
            wakeThread = new Thread(() =>
            {
                try
                {
                    WaitHandle[] handles = [stopWakeListener.WaitHandle, showEvent];
                    while (WaitHandle.WaitAny(handles) == 1)
                    {
                        tray.ShowSettingsFromExternalSignal();
                    }
                }
                catch
                {
                    // Ignore handle disposal races during shutdown.
                }
            })
            {
                Name = "VMVolumeGuardWakeListener",
                IsBackground = true
            };
            wakeThread.Start();
        }

        if (openSettings)
        {
            tray.ShowSettingsFromExternalSignal();
        }

        try
        {
            Application.Run(tray);
        }
        finally
        {
            stopWakeListener.Set();
            wakeThread?.Join(TimeSpan.FromSeconds(2));
        }
        return 0;
    }

    private static EventWaitHandle? CreateShowSettingsEvent(RotatingFileLogger logger)
    {
        try
        {
            var security = new EventWaitHandleSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                security.AddAccessRule(new EventWaitHandleAccessRule(
                    currentUser,
                    EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                    AccessControlType.Allow));
            }

            return EventWaitHandleAcl.Create(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: ShowSettingsEventName,
                createdNew: out _,
                eventSecurity: security);
        }
        catch (Exception ex)
        {
            logger.Warn($"Failed to create cross-elevation wake event: {ex.Message}");
            return null;
        }
    }

    private static void TrySignalExistingInstanceToShowSettings()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowSettingsEventName, out var existing))
            {
                using (existing)
                {
                    existing.Set();
                }
            }
        }
        catch
        {
            // Silently exit if existing instance cannot be signaled.
        }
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
                applyInitialVolumeOnStartup = migrated.ApplyInitialVolumeOnStartup,
                language = migrated.Language,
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
                audiodgState = audiodgState.ToString(),
                rememberVolume = config.RememberVolume,
                applyInitialVolumeOnStartup = config.ApplyInitialVolumeOnStartup,
                language = config.Language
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
