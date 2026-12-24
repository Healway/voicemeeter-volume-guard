using System.Text;

namespace VoicemeeterVolumeGuard.Core.Logging;

public sealed class RotatingFileLogger
{
    private const string CrossProcessMutexName = @"Local\VoicemeeterVolumeGuard_LogLock";

    private readonly object _lock = new();
    private readonly long _maxBytes;
    private readonly int _retainedFiles;

    public string LogFilePath { get; }

    public RotatingFileLogger(string logFilePath, long maxBytes = 2 * 1024 * 1024, int retainedFiles = 3)
    {
        LogFilePath = Path.GetFullPath(logFilePath);
        _maxBytes = Math.Max(64 * 1024, maxBytes);
        _retainedFiles = Math.Clamp(retainedFiles, 1, 10);
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    public void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
        lock (_lock)
        {
            Mutex? mutex = null;
            var acquired = false;
            try
            {
                mutex = new Mutex(false, CrossProcessMutexName);
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(500));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                var dir = Path.GetDirectoryName(LogFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (acquired)
                {
                    RotateIfNeeded();
                }
                File.AppendAllText(LogFilePath, line, new UTF8Encoding(false));
            }
            catch
            {
                // Logging must never crash the audio guard.
            }
            finally
            {
                if (acquired && mutex is not null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex?.Dispose();
            }
        }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(LogFilePath)) return;
        var info = new FileInfo(LogFilePath);
        if (info.Length < _maxBytes) return;

        for (var i = _retainedFiles - 1; i >= 1; i--)
        {
            var src = $"{LogFilePath}.{i}";
            var dst = $"{LogFilePath}.{i + 1}";
            if (File.Exists(src))
            {
                File.Move(src, dst, overwrite: true);
            }
        }

        File.Move(LogFilePath, $"{LogFilePath}.1", overwrite: true);
    }
}
