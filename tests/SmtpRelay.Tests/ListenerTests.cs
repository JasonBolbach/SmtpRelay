using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

public class ListenerTests
{
    private sealed record Sent(MimeMessage Message, string Sender, IReadOnlyList<string> Recipients);

    private sealed class FakeUpstream(Func<Sent, string>? behave = null) : IUpstreamSender
    {
        public List<Sent> Messages { get; } = [];

        public Task<string> SendAsync(MimeMessage message, string envelopeSender, IReadOnlyList<string> recipients, CancellationToken ct)
        {
            var s = new Sent(message, envelopeSender, recipients);
            Messages.Add(s);
            return Task.FromResult(behave?.Invoke(s) ?? "250 fake ok");
        }
    }

    private sealed class FailingUpstream(UpstreamException ex) : IUpstreamSender
    {
        public Task<string> SendAsync(MimeMessage m, string s, IReadOnlyList<string> r, CancellationToken ct) => throw ex;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static (ConfigHolder, int) Config(Action<RelayConfig>? tweak = null)
    {
        var port = FreePort();
        var c = new RelayConfig();
        c.Listen.Addresses = ["127.0.0.1"];
        c.Listen.Plain = new ListenerConfig { Enabled = true, Port = port };
        c.Listen.StartTls.Enabled = false;
        c.Listen.ImplicitTls.Enabled = false;
        c.AllowedClients = ["127.0.0.1"];
        c.Rewrite.FromAddress = "relay@client.com";
        tweak?.Invoke(c);
        return (new ConfigHolder(c), port);
    }

    private static SmtpListenerHost Host(ConfigHolder h, IUpstreamSender up)
    {
        var host = new SmtpListenerHost(h, () => up, NullLoggerFactory.Instance);
        host.Start();
        return host;
    }

    private static MimeMessage Printer()
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("HP Scanner", "scanner@hp.local"));
        m.To.Add(MailboxAddress.Parse("bob@example.org"));
        m.Subject = "Scan";
        m.Body = new TextPart("plain") { Text = "body" };
        return m;
    }

    [Fact]
    public async Task No_auth_message_is_forwarded_with_rewritten_from_and_reply_to()
    {
        var (cfg, port) = Config();
        var up = new FakeUpstream();
        await using var host = Host(cfg, up);

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        await client.SendAsync(FormatOptions.Default, Printer()); // would throw on a non-2xx reply
        await client.DisconnectAsync(true);

        var sent = Assert.Single(up.Messages);
        Assert.Equal("relay@client.com", sent.Sender);
        Assert.Equal("relay@client.com", sent.Message.From.Mailboxes.Single().Address);
        Assert.Equal("scanner@hp.local", sent.Message.ReplyTo.Mailboxes.Single().Address);
        Assert.Equal(["bob@example.org"], sent.Recipients);
        Assert.True(sent.Message.Headers.Contains(HeaderId.Date));
        Assert.False(string.IsNullOrEmpty(sent.Message.MessageId));
    }

    [Fact]
    public async Task Any_username_and_password_is_accepted()
    {
        var (cfg, port) = Config();
        var up = new FakeUpstream();
        await using var host = Host(cfg, up);

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        await client.AuthenticateAsync("made-up", "nonsense");
        await client.SendAsync(FormatOptions.Default, Printer());
        await client.DisconnectAsync(true);

        Assert.Single(up.Messages);
    }

    [Fact]
    public async Task Envelope_recipients_are_used_so_bcc_works()
    {
        var (cfg, port) = Config();
        var up = new FakeUpstream();
        await using var host = Host(cfg, up);

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        var m = Printer();
        m.Bcc.Add(MailboxAddress.Parse("hidden@example.org"));
        await client.SendAsync(FormatOptions.Default, m);

        Assert.Equivalent(new[] { "bob@example.org", "hidden@example.org" }, up.Messages.Single().Recipients);
    }

    [Fact]
    public async Task Client_outside_allowed_list_is_rejected_with_554()
    {
        var (cfg, port) = Config(c => c.AllowedClients = ["10.99.99.0/24"]);
        var up = new FakeUpstream();
        await using var host = Host(cfg, up);

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(FormatOptions.Default, Printer()));

        Assert.Equal(554, (int)ex.StatusCode);
        Assert.Empty(up.Messages);
    }

    [Fact]
    public async Task Recipient_not_in_allowed_list_is_rejected()
    {
        var (cfg, port) = Config(c => c.AllowedRecipients = ["@mycompany.com"]);
        var up = new FakeUpstream();
        await using var host = Host(cfg, up);

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(FormatOptions.Default, Printer())); // bob@example.org
        Assert.Empty(up.Messages);
    }

    [Fact]
    public async Task Upstream_failure_is_returned_to_the_client_with_its_code_and_text()
    {
        var (cfg, port) = Config();
        await using var host = Host(cfg, new FailingUpstream(new UpstreamException(535, "Upstream authentication failed: bad password")));

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(FormatOptions.Default, Printer()));

        Assert.Equal(535, (int)ex.StatusCode);
        Assert.Contains("bad password", ex.Message);
    }

    [Fact]
    public async Task Upstream_connection_failure_gives_451()
    {
        var (cfg, port) = Config();
        await using var host = Host(cfg, new FailingUpstream(new UpstreamException(451, "Upstream unavailable")));

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(FormatOptions.Default, Printer()));
        Assert.Equal(451, (int)ex.StatusCode);
    }

    [Fact]
    public async Task Config_changes_apply_without_restart()
    {
        var (cfg, port) = Config();
        var up = new FakeUpstream();
        await using var host = Host(cfg, up);

        var next = new RelayConfig
        {
            Listen = cfg.Current.Listen, AllowedClients = cfg.Current.AllowedClients,
            Rewrite = new RewriteConfig { FromAddress = "other@client.com" },
        };
        cfg.Update(next);

        using var client = new SmtpClient();
        await client.ConnectAsync("127.0.0.1", port, MailKit.Security.SecureSocketOptions.None);
        await client.SendAsync(FormatOptions.Default, Printer());
        Assert.Equal("other@client.com", up.Messages.Single().Sender);
    }

    [Fact]
    public async Task Tls_listener_without_certificate_is_not_started()
    {
        var (cfg, _) = Config(c => c.Listen.StartTls = new ListenerConfig { Enabled = true, Port = FreePort() });
        await using var host = Host(cfg, new FakeUpstream());
        Assert.Single(host.Bound); // only the plain one
    }

    [Theory]
    [InlineData("a@mycompany.com", true)]
    [InlineData("A@MyCompany.com", true)]
    [InlineData("vip@other.com", true)]
    [InlineData("x@other.com", false)]
    [InlineData("a@sub.mycompany.com", false)]
    public void Recipient_patterns(string address, bool expected) =>
        Assert.Equal(expected, AccessRules.IsRecipientAllowed(["@mycompany.com", "vip@other.com"], address));

    [Fact]
    public void Empty_recipient_list_allows_everything() =>
        Assert.True(AccessRules.IsRecipientAllowed([], "anyone@anywhere.net"));
}
