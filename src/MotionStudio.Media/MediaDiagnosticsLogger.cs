using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MotionStudio.Core;

namespace MotionStudio.Media;

/// <summary>
/// Thread-safe diagnostic logger for media import, FFmpeg initialization, probing, thumbnails, and frame decoding.
/// Writes to %LOCALAPPDATA%\MotionStudio\Logs\media_engine.log, System.Diagnostics.Trace, and a bounded in-memory buffer.
/// </summary>
public sealed class MediaDiagnosticsLogger : IMediaDiagnosticsLogger
{
    private const int MaxRingEntries = 500;
    private const long MaxLogFileBytes = 5L * 1024 * 1024;

    public static MediaDiagnosticsLogger Shared { get; } = new();

    private readonly object _fileLock = new();
    private readonly ConcurrentQueue<string> _recentEntries = new();
    private int _entryCount;

    public string LogFilePath { get; }

    public MediaDiagnosticsLogger(string? customLogFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customLogFilePath))
        {
            LogFilePath = customLogFilePath;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var logsDir = string.IsNullOrEmpty(localAppData)
                ? Path.Combine(Path.GetTempPath(), "MotionStudio", "Logs")
                : Path.Combine(localAppData, "MotionStudio", "Logs");
            LogFilePath = Path.Combine(logsDir, "media_engine.log");
        }

        try
        {
            var dir = Path.GetDirectoryName(LogFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch
        {
            // Never throw from logger initialization
        }
    }

    public void LogInfo(string category, string message)
        => WriteEntry("INFO", category, message, null);

    public void LogWarning(string category, string message)
        => WriteEntry("WARN", category, message, null);

    public void LogError(string category, string message, Exception? exception = null)
        => WriteEntry("ERROR", category, message, exception);

    public IReadOnlyList<string> GetRecentEntries(int maxCount = 100)
    {
        var snapshot = _recentEntries.ToArray();
        if (snapshot.Length <= maxCount)
        {
            return snapshot;
        }

        return snapshot[^maxCount..];
    }

    private void WriteEntry(string level, string category, string message, Exception? exception)
    {
        var sb = new StringBuilder(256);
        sb.Append('[')
          .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"))
          .Append("] [")
          .Append(level)
          .Append("] [")
          .Append(string.IsNullOrWhiteSpace(category) ? "Media" : category)
          .Append("] [T")
          .Append(Environment.CurrentManagedThreadId)
          .Append("] ")
          .Append(message);

        if (exception is not null)
        {
            sb.AppendLine()
              .Append("  Exception: ")
              .Append(exception.GetType().FullName)
              .Append(": ")
              .AppendLine(exception.Message)
              .Append("  StackTrace: ")
              .Append(exception.StackTrace ?? "(no stack trace)");

            if (exception.InnerException is not null)
            {
                sb.AppendLine()
                  .Append("  InnerException: ")
                  .Append(exception.InnerException.GetType().FullName)
                  .Append(": ")
                  .Append(exception.InnerException.Message);
            }
        }

        var formatted = sb.ToString();

        _recentEntries.Enqueue(formatted);
        if (Interlocked.Increment(ref _entryCount) > MaxRingEntries)
        {
            while (_recentEntries.Count > MaxRingEntries && _recentEntries.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _entryCount);
            }
        }

        try
        {
            Trace.WriteLine(formatted);
        }
        catch
        {
            // Ignore trace listener errors
        }

        try
        {
            lock (_fileLock)
            {
                var dir = Path.GetDirectoryName(LogFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(LogFilePath))
                {
                    var info = new FileInfo(LogFilePath);
                    if (info.Length > MaxLogFileBytes)
                    {
                        var backupPath = LogFilePath + ".old";
                        File.Copy(LogFilePath, backupPath, overwrite: true);
                        File.WriteAllText(LogFilePath, string.Empty, Encoding.UTF8);
                    }
                }

                File.AppendAllText(LogFilePath, formatted + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Never let log I/O crash the application
        }
    }
}
