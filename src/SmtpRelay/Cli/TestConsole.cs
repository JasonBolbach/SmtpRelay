using System.Text;
using MailKit;
using SmtpRelay.Logging;

namespace SmtpRelay.Cli;

/// <summary>Timestamped, colour-coded console output for --test-upstream. Also mirrors every line to the log file.</summary>
public sealed class TestConsole
{
    public const string FileCategory = "TEST.Console";
    private readonly object _lock = new();

    /// <summary>Set once the logger factory exists; mirrors console lines into the log file.</summary>
    public ILogger? FileLogger { get; set; }

    public void Info(string text) => Write(LogLevel.Information, text, ConsoleColor.Gray);
    public void Ok(string text) => Write(LogLevel.Information, text, ConsoleColor.Green);
    public void Warn(string text) => Write(LogLevel.Warning, text, ConsoleColor.Yellow);
    public void Error(string text) => Write(LogLevel.Error, text, ConsoleColor.Red);
    public void Detail(string text) => Write(LogLevel.Debug, "  " + text, ConsoleColor.DarkCyan);
    public void Client(string line) => Write(LogLevel.Debug, "C: " + line, ConsoleColor.White);
    public void Server(string line) => Write(LogLevel.Debug, "S: " + line, ConsoleColor.Cyan);

    /// <summary>Console only; used for lines that already reach the log file another way.</summary>
    public void ConsoleOnly(LogLevel level, string text) => Print(level, text, level switch
    {
        LogLevel.Error or LogLevel.Critical => ConsoleColor.Red,
        LogLevel.Warning => ConsoleColor.Yellow,
        _ => ConsoleColor.DarkGray,
    });

    private void Write(LogLevel level, string text, ConsoleColor color)
    {
        Print(level, text, color);
        FileLogger?.Log(level, "{Message}", text);
    }

    private void Print(LogLevel level, string text, ConsoleColor color)
    {
        lock (_lock)
        {
            var old = Console.ForegroundColor;
            try
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write($"{DateTime.Now:HH:mm:ss.fff} ");
                Console.ForegroundColor = color;
                Console.WriteLine(text);
            }
            finally { Console.ForegroundColor = old; }
        }
    }

    public static string Mask(string? secret, bool reveal) =>
        string.IsNullOrEmpty(secret) ? "(empty)" : reveal ? secret : "********";
}

/// <summary>Sends the senders' own log lines (connecting, HTTP calls, ...) to the console.</summary>
public sealed class ConsoleVerboseProvider(TestConsole console) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) =>
        categoryName == TestConsole.FileCategory ? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance : new L(console);

    public void Dispose() { }

    private sealed class L(TestConsole console) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (exception is not null) text += Environment.NewLine + exception;
            console.ConsoleOnly(logLevel, text);
        }
    }
}

/// <summary>MailKit protocol logger that prints each SMTP line to the console, masking AUTH unless LogCredentials is on.</summary>
public sealed class ConsoleProtocolLogger(TestConsole console, bool logCredentials) : IProtocolLogger
{
    private readonly AuthMasker _masker = new(logCredentials);
    private readonly StringBuilder _client = new();
    private readonly StringBuilder _server = new();

    public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }

    public void LogConnect(Uri uri) => console.Info($"SMTP connect {uri}");

    public void LogClient(byte[] buffer, int offset, int count) => Feed(_client, buffer, offset, count, fromClient: true);

    public void LogServer(byte[] buffer, int offset, int count) => Feed(_server, buffer, offset, count, fromClient: false);

    private void Feed(StringBuilder partial, byte[] buffer, int offset, int count, bool fromClient)
    {
        partial.Append(Encoding.UTF8.GetString(buffer, offset, count));
        string text;
        int nl;
        while ((text = partial.ToString()).Contains('\n'))
        {
            nl = text.IndexOf('\n');
            var line = text[..nl].TrimEnd('\r');
            partial.Remove(0, nl + 1);
            var shown = _masker.Process(line, fromClient);
            if (fromClient) console.Client(shown); else console.Server(shown);
        }
    }

    public void Dispose() { }
}
