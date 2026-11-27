using System.Text;

namespace Ferry.Core;

/// <summary>
/// Small thread-safe file logger. Writes one file per day and keeps a week of history.
/// Until <see cref="Initialize"/> is called, messages only go to the debugger.
/// </summary>
public static class Log
{
    static readonly object Gate = new();
    static string? _directory;
    static StreamWriter? _writer;
    static DateOnly _currentDay;

    public static string? LogDirectory
    {
        get { lock (Gate) return _directory; }
    }

    public static void Initialize(string directory)
    {
        lock (Gate)
        {
            _directory = directory;
            Directory.CreateDirectory(directory);
            OpenFileForToday();
            PruneOldFiles(directory);
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            _writer?.Dispose();
            _writer = null;
            _directory = null;
        }
    }

    public static void Info(string message) => Write("INFO", message, null, includeStack: false);

    public static void Warn(string message, Exception? exception = null) => Write("WARN", message, exception, includeStack: false);

    public static void Error(string message, Exception? exception = null) => Write("FAIL", message, exception, includeStack: true);

    static void Write(string level, string message, Exception? exception, bool includeStack)
    {
        var line = new StringBuilder(160)
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(' ').Append(level).Append("  ").Append(message);

        if (exception is not null)
        {
            line.AppendLine().Append("      ");
            line.Append(includeStack ? exception.ToString() : $"{exception.GetType().Name}: {exception.Message}");
        }

        var text = line.ToString();
        System.Diagnostics.Debug.WriteLine(text);

        lock (Gate)
        {
            if (_directory is null) return;
            try
            {
                if (DateOnly.FromDateTime(DateTime.Now) != _currentDay) OpenFileForToday();
                _writer?.WriteLine(text);
            }
            catch (IOException)
            {
                // Logging must never take the app down.
            }
        }
    }

    static void OpenFileForToday()
    {
        _writer?.Dispose();
        _currentDay = DateOnly.FromDateTime(DateTime.Now);
        var path = Path.Combine(_directory!, $"ferry-{_currentDay:yyyyMMdd}.log");
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    static void PruneOldFiles(string directory)
    {
        var cutoff = DateTime.Now.AddDays(-7);
        foreach (var file in Directory.EnumerateFiles(directory, "ferry-*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
