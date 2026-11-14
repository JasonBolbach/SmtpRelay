using System.Text;

namespace SmtpRelay.Logging;

/// <summary>Per-connection context. Push with <c>logger.BeginScope(new SessionScope(...))</c>.</summary>
public sealed record SessionScope(string SessionId, string Client, string Listener);

/// <summary>Plugs <see cref="FileLogWriter"/> into Microsoft.Extensions.Logging.</summary>
public sealed class FileLoggerProvider(FileLogWriter writer, LogLevel minLevel) : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ILogger CreateLogger(string categoryName) => new FileLogger(writer, minLevel, () => _scopes);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose() => writer.Dispose();

    public static LogLevel ParseLevel(string? text) =>
        Enum.TryParse<LogLevel>(text, ignoreCase: true, out var l) ? l : LogLevel.Information;

    private sealed class FileLogger(FileLogWriter writer, LogLevel minLevel, Func<IExternalScopeProvider> scopes) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => scopes().Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= minLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            SessionScope? session = null;
            scopes().ForEachScope((s, _) => { if (s is SessionScope ss) session = ss; }, (object?)null);

            var message = new StringBuilder(formatter(state, exception));
            if (exception is not null)
            {
                // Full exception type, message, inner exceptions and stack trace.
                message.AppendLine().Append(exception.ToString());
            }

            var level = logLevel switch
            {
                LogLevel.Trace => "TRACE", LogLevel.Debug => "DEBUG", LogLevel.Information => "INFO",
                LogLevel.Warning => "WARN", LogLevel.Error => "ERROR", _ => "FATAL",
            };
            var line = FileLogWriter.Format(DateTimeOffset.Now, level,
                session?.SessionId ?? "-", session?.Client ?? "-", session?.Listener ?? "-", message.ToString());
            writer.WriteLine(DateTimeOffset.Now, line);
        }
    }
}
