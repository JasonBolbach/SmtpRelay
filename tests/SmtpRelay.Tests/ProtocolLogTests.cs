using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmtpRelay.Certificates;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

public class ProtocolLogTests
{
    // ---------- SessionTap (pure logic) ----------

    private static (SessionTap Tap, List<string> Lines) NewTap(bool creds = false, bool bodies = false)
    {
        var lines = new List<string>();
        return (new SessionTap(lines.Add, creds, bodies), lines);
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Lines_are_labelled_by_direction_and_reassembled_across_chunks()
    {
        var (tap, lines) = NewTap();
        tap.FromServer(B("220 smtprelay.local ESMTP ready\r\n"));
        tap.FromClient(B("EHL"));
        tap.FromClient(B("O client.local\r\nMAIL FROM:<a@b.c>\r\n"));
        tap.FromServer(B("250-smtprelay.local\r\n250 AUTH PLAIN LOGIN\r\n"));

        Assert.Equal(
        [
            "S: 220 smtprelay.local ESMTP ready",
            "C: EHLO client.local",
            "C: MAIL FROM:<a@b.c>",
            "S: 250-smtprelay.local",
            "S: 250 AUTH PLAIN LOGIN",
        ], lines);
    }

    [Fact]
    public void Auth_payloads_are_masked_for_plain_and_login()
    {
        var (tap, lines) = NewTap();
        tap.FromClient(B("AUTH PLAIN AHVzZXIAcGFzcw==\r\n"));
        tap.FromServer(B("235 2.7.0 Accepted\r\n"));
        tap.FromClient(B("AUTH LOGIN\r\n"));
        tap.FromServer(B("334 VXNlcm5hbWU6\r\n"));
        tap.FromClient(B("dXNlcg==\r\n"));
        tap.FromServer(B("334 UGFzc3dvcmQ6\r\n"));
        tap.FromClient(B("cGFzcw==\r\n"));

        Assert.Contains("C: AUTH PLAIN ***", lines);
        Assert.Equal(2, lines.Count(l => l == "C: ***"));
        Assert.DoesNotContain(lines, l => l.Contains("AHVzZXIAcGFzcw==") || l.Contains("dXNlcg==") || l.Contains("cGFzcw=="));
    }

    [Fact]
    public void Auth_payloads_are_shown_when_LogCredentials_is_on()
    {
        var (tap, lines) = NewTap(creds: true);
        tap.FromClient(B("AUTH PLAIN AHVzZXIAcGFzcw==\r\n"));
        Assert.Contains("C: AUTH PLAIN AHVzZXIAcGFzcw==", lines);
    }

    [Fact]
    public void Message_data_is_summarised_unless_bodies_are_enabled()
    {
        var (tap, lines) = NewTap();
        tap.FromClient(B("DATA\r\n"));
        tap.FromServer(B("354 End data with <CR><LF>.<CR><LF>\r\n"));
        tap.FromClient(B("Subject: secret\r\n\r\nbody text\r\n.\r\n"));
        tap.FromServer(B("250 OK\r\n"));

        Assert.DoesNotContain(lines, l => l.Contains("secret") || l.Contains("body text"));
        Assert.Contains(lines, l => l.StartsWith("C: [message data: 3 line(s)"));
        Assert.Equal("C: .", lines[^2]);
        Assert.Equal("S: 250 OK", lines[^1]);
    }

    [Fact]
    public void Message_data_is_shown_when_LogMessageBodies_is_on()
    {
        var (tap, lines) = NewTap(bodies: true);
        tap.FromClient(B("DATA\r\n"));
        tap.FromServer(B("354 go\r\n"));
        tap.FromClient(B("Subject: hello\r\n\r\nbody text\r\n.\r\n"));
        Assert.Contains("C: Subject: hello", lines);
        Assert.Contains("C: body text", lines);
    }

    [Fact]
    public void Commands_after_data_are_logged_normally_again()
    {
        var (tap, lines) = NewTap();
        tap.FromClient(B("DATA\r\n"));
        tap.FromServer(B("354 go\r\n"));
        tap.FromClient(B("x\r\n.\r\n"));
        tap.FromClient(B("QUIT\r\n"));
        Assert.Equal("C: QUIT", lines[^1]);
    }

    [Fact]
    public void Very_long_lines_are_truncated_and_control_characters_replaced()
    {
        var (tap, lines) = NewTap();
        tap.FromClient(B(new string('x', 5000) + "\r\n"));
        tap.FromClient(B("A\u0001B\r\n"));
        Assert.Contains("more characters", lines[0]);
        Assert.True(lines[0].Length < 1100);
        Assert.Equal("C: A?B", lines[1]);
    }

    // ---------- Real sessions through the listener ----------

    private sealed class CaptureProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new L(categoryName, Lines);
        public void Dispose() { }

        private sealed class L(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                lines.Enqueue($"{category}|{formatter(state, exception)}");
        }
    }

    private sealed class FakeUpstream : IUpstreamSender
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

    private static MimeMessage Mail()
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("scanner@hp.local"));
        m.To.Add(MailboxAddress.Parse("bob@example.org"));
        m.Subject = "Top secret subject";
        m.Body = new TextPart("plain") { Text = "very private body" };
        return m;
    }

    private static (SmtpListenerHost Host, CaptureProvider Log, int Plain, int StartTls, int Implicit) Start(Action<RelayConfig>? tweak = null)
    {
        var g = CertificateGenerator.Generate(["localhost"], [], 1);
        var c = new RelayConfig();
        c.Listen.Addresses = ["127.0.0.1"];
        c.Listen.Plain = new ListenerConfig { Enabled = true, Port = FreePort() };
        c.Listen.StartTls = new ListenerConfig { Enabled = true, Port = FreePort() };
        c.Listen.ImplicitTls = new ListenerConfig { Enabled = true, Port = FreePort() };
        c.AllowedClients = ["127.0.0.1"];
        c.Rewrite.FromAddress = "relay@client.com";
        c.Certificate = new CertificateConfig { PfxBase64 = g.PfxBase64, PfxPassword = g.PfxPassword, Thumbprint = g.Thumbprint };
        c.Logging.LogProtocol = true;
        tweak?.Invoke(c);

        var capture = new CaptureProvider();
        var factory = LoggerFactory.Create(b => { b.SetMinimumLevel(LogLevel.Trace); b.AddProvider(capture); });
        var host = new SmtpListenerHost(new ConfigHolder(c), () => new FakeUpstream(), factory);
        host.Start();
        return (host, capture, c.Listen.Plain.Port, c.Listen.StartTls.Port, c.Listen.ImplicitTls.Port);
    }

    private static List<string> Protocol(CaptureProvider p) =>
        p.Lines.Where(l => l.StartsWith("Protocol|")).Select(l => l["Protocol|".Length..]).ToList();

    [Fact]
    public async Task Plain_session_logs_both_directions_without_message_content()
    {
        var (host, log, port, _, _) = Start();
        await using var _h = host;

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None);
        await client.SendAsync(FormatOptions.Default, Mail());
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        var lines = Protocol(log);
        Assert.Contains(lines, l => l.StartsWith("S: 220"));
        Assert.Contains(lines, l => l.StartsWith("C: EHLO"));
        Assert.Contains(lines, l => l.StartsWith("S: 250"));
        Assert.Contains(lines, l => l == "C: MAIL FROM:<scanner@hp.local>" || l.StartsWith("C: MAIL FROM:<scanner@hp.local>"));
        Assert.Contains(lines, l => l.StartsWith("C: RCPT TO:<bob@example.org>"));
        Assert.Contains("C: DATA", lines);
        Assert.Contains(lines, l => l.StartsWith("S: 354"));
        Assert.Contains(lines, l => l.StartsWith("C: [message data:"));
        Assert.Contains("C: QUIT", lines);
        Assert.DoesNotContain(lines, l => l.Contains("Top secret subject") || l.Contains("very private body"));
    }

    [Fact]
    public async Task Auth_login_credentials_are_masked_in_the_live_log()
    {
        var (host, log, port, _, _) = Start();
        await using var _h = host;

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None);
        await client.AuthenticateAsync("scanuser", "hunter2-secret");
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        var all = string.Join("\n", Protocol(log));
        Assert.Contains("AUTH", all);
        Assert.DoesNotContain("hunter2-secret", all);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("\0scanuser\0hunter2-secret")), all);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("hunter2-secret")), all);
        Assert.Contains("***", all);
    }

    [Fact]
    public async Task LogCredentials_true_shows_the_auth_payload()
    {
        var (host, log, port, _, _) = Start(c => c.Logging.LogCredentials = true);
        await using var _h = host;

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None);
        await client.AuthenticateAsync("scanuser", "hunter2-secret");
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        var all = string.Join("\n", Protocol(log));
        var userB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("scanuser"));
        var plainB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0scanuser\0hunter2-secret"));
        Assert.True(all.Contains(userB64) || all.Contains(plainB64));
    }

    [Fact]
    public async Task Starttls_session_is_logged_through_the_upgrade()
    {
        var (host, log, _, port, _) = Start();
        await using var _h = host;

        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.StartTls);
        await client.SendAsync(FormatOptions.Default, Mail());
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        var lines = Protocol(log);
        var starttls = lines.FindIndex(l => l.StartsWith("C: STARTTLS"));
        var negotiated = lines.FindIndex(l => l.StartsWith("-- TLS negotiated"));
        Assert.True(starttls >= 0, "STARTTLS command not logged");
        Assert.True(negotiated > starttls, "TLS upgrade marker missing or out of order");
        // Commands after the upgrade (decrypted) are still logged.
        Assert.Contains(lines.Skip(negotiated), l => l.StartsWith("C: MAIL FROM"));
        Assert.Contains(lines.Skip(negotiated), l => l.StartsWith("S: 250"));
    }

    [Fact]
    public async Task Implicit_tls_session_is_logged()
    {
        var (host, log, _, _, port) = Start();
        await using var _h = host;

        using var client = new SmtpClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.SslOnConnect);
        await client.SendAsync(FormatOptions.Default, Mail());
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        var lines = Protocol(log);
        Assert.True(lines.Any(l => l.StartsWith("-- TLS")), "no TLS marker; got: " + string.Join(" / ", lines));
        Assert.Contains(lines, l => l.StartsWith("S: 220"));
        Assert.Contains(lines, l => l.StartsWith("C: RCPT TO"));
    }

    [Fact]
    public async Task LogProtocol_off_logs_no_protocol_lines()
    {
        var (host, log, port, _, _) = Start(c => c.Logging.LogProtocol = false);
        await using var _h = host;

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None);
        await client.SendAsync(FormatOptions.Default, Mail());
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        Assert.Empty(Protocol(log));
        // The normal per-session lines are still there.
        Assert.Contains(log.Lines, l => l.Contains("RCPT TO:<bob@example.org>"));
    }

    [Fact]
    public async Task Auth_mechanism_and_username_are_logged_even_with_protocol_logging_off()
    {
        var (host, log, port, _, _) = Start(c => c.Logging.LogProtocol = false);
        await using var _h = host;

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None);
        await client.AuthenticateAsync("scanuser", "hunter2-secret");
        await client.DisconnectAsync(true);
        await Task.Delay(300);

        Assert.Contains(log.Lines, l => l.Contains("AUTH mechanism"));
        Assert.Contains(log.Lines, l => l.Contains("AUTH accepted for user 'scanuser'"));
        Assert.DoesNotContain(log.Lines, l => l.Contains("hunter2-secret"));
    }
}
