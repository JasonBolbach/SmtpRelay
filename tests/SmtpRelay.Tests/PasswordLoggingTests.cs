using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

public class PasswordLoggingTests
{
    private const string SpacedPassword = "  pa ss  "; // leading, inner and trailing spaces

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => new L(Lines);
        public void Dispose() { }

        private sealed class L(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> f) =>
                lines.Enqueue(f(state, ex));
        }
    }

    private sealed class Recorder : IUpstreamSender
    {
        public Task<string> SendAsync(MimeMessage m, string s, IReadOnlyList<string> r, CancellationToken ct) => Task.FromResult("ok");
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static (SmtpListenerHost Host, int Port, Capture ServerLog) Server(bool logCredentials)
    {
        var port = FreePort();
        var c = new RelayConfig();
        c.Listen.Addresses = ["127.0.0.1"];
        c.Listen.Plain = new ListenerConfig { Enabled = true, Port = port };
        c.Listen.StartTls.Enabled = false;
        c.Listen.ImplicitTls.Enabled = false;
        c.AllowedClients = ["127.0.0.1"];
        c.Logging.LogCredentials = logCredentials;
        var capture = new Capture();
        var factory = LoggerFactory.Create(b => { b.SetMinimumLevel(LogLevel.Trace); b.AddProvider(capture); });
        var host = new SmtpListenerHost(new ConfigHolder(c), () => new Recorder(), factory);
        host.Start();
        return (host, port, capture);
    }

    private static MimeMessage Mail()
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("a@b.c"));
        m.To.Add(MailboxAddress.Parse("bob@example.org"));
        m.Subject = "s";
        m.Body = new TextPart("plain") { Text = "x" };
        return m;
    }

    private static async Task<(Capture Log, string Sent)> SendThroughSender(int port, bool logCredentials)
    {
        var capture = new Capture();
        var logger = LoggerFactory.Create(b => { b.SetMinimumLevel(LogLevel.Trace); b.AddProvider(capture); }).CreateLogger("Upstream");
        var sender = new SmtpSender(new SmtpUpstreamConfig
        {
            Host = "127.0.0.1", Port = port, Security = UpstreamSecurity.None,
            Username = "scanuser", Password = SpacedPassword, AuthMechanism = UpstreamAuth.Plain,
        }, TimeSpan.FromSeconds(5), logger, null, null, () => logCredentials);
        await sender.SendAsync(Mail(), "a@b.c", ["bob@example.org"], default);
        return (capture, SpacedPassword);
    }

    [Fact]
    public async Task Upstream_login_shows_the_password_in_brackets_when_LogCredentials_is_on()
    {
        var (host, port, _) = Server(false);
        await using var _h = host;

        var (log, _) = await SendThroughSender(port, logCredentials: true);

        Assert.Contains(log.Lines, l => l.Contains($"password [{SpacedPassword}]"));
    }

    [Fact]
    public async Task Upstream_login_hides_the_password_when_LogCredentials_is_off()
    {
        var (host, port, _) = Server(false);
        await using var _h = host;

        var (log, _) = await SendThroughSender(port, logCredentials: false);

        Assert.DoesNotContain(log.Lines, l => l.Contains("pa ss"));
        Assert.DoesNotContain(log.Lines, l => l.Contains("password ["));
    }

    [Fact]
    public async Task The_password_is_sent_exactly_as_configured_with_no_trimming()
    {
        // The receiving relay logs what it was sent; spaces must survive the whole trip.
        var (host, port, serverLog) = Server(logCredentials: true);
        await using var _h = host;

        await SendThroughSender(port, logCredentials: false);

        Assert.Contains(serverLog.Lines, l => l.Contains($"password [{SpacedPassword}]"));
    }

    [Fact]
    public async Task Inbound_auth_line_hides_the_password_by_default_and_brackets_it_when_enabled()
    {
        foreach (var on in new[] { false, true })
        {
            var (host, port, serverLog) = Server(on);
            await using var _h = host;
            using var client = new MailKit.Net.Smtp.SmtpClient();
            await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None);
            await client.AuthenticateAsync("scanuser", "hunter2");
            await client.DisconnectAsync(true);
            await Task.Delay(200);

            if (on) Assert.Contains(serverLog.Lines, l => l.Contains("password [hunter2]"));
            else Assert.DoesNotContain(serverLog.Lines, l => l.Contains("hunter2"));
        }
    }
}
