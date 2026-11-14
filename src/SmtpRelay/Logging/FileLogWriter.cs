using System.Globalization;
using System.Text;

namespace SmtpRelay.Logging;

/// <summary>Thread-safe daily-rolling plain text log: logs\relay-YYYYMMDD.log.</summary>
public sealed class FileLogWriter : IDisposable
{
    private readonly string _directory;
    private readonly int _retentionDays;
    private readonly object _lock = new();
    private StreamWriter? _writer;
    private DateOnly _currentDay;

    public FileLogWriter(string configuredPath, int retentionDays)
    {
        _directory = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(AppContext.BaseDirectory, configuredPath);
        _retentionDays = Math.Max(1, retentionDays);
    }

    public string Directory => _directory;

    public static string FileNameFor(DateOnly day) => $"relay-{day:yyyyMMdd}.log";

    /// <summary>
    /// Format: timestamp(local, with UTC offset) level session client listener message.
    /// </summary>
    public static string Format(DateTimeOffset time, string level, string session, string client, string listener, string message) =>
        $"{time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} {level,-5} [{session}] {client} {listener} {message}";

    public void WriteLine(DateTimeOffset time, string line)
    {
        lock (_lock)
        {
            try
            {
                var day = DateOnly.FromDateTime(time.LocalDateTime);
                if (_writer is null || day != _currentDay) Roll(day);
                _writer!.WriteLine(line);
            }
            catch (IOException) { /* logging must never take the service down */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Roll(DateOnly day)
    {
        _writer?.Dispose();
        System.IO.Directory.CreateDirectory(_directory);
        var stream = new FileStream(Path.Combine(_directory, FileNameFor(day)), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        _currentDay = day;
        DeleteOldFiles(day);
    }

    private void DeleteOldFiles(DateOnly today)
    {
        var cutoff = today.AddDays(-_retentionDays);
        foreach (var file in System.IO.Directory.EnumerateFiles(_directory, "relay-????????.log"))
        {
            var stamp = Path.GetFileNameWithoutExtension(file)["relay-".Length..];
            if (DateOnly.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d < cutoff)
            {
                try { File.Delete(file); } catch (IOException) { }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock) { _writer?.Dispose(); _writer = null; }
    }
}
