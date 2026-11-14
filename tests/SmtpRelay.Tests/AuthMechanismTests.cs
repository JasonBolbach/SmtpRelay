using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MailKit;
using MailKit.Security;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

public class AuthMechanismTests
{
    private sealed class Recorder : IUpstreamSender
    {
        public int Count;
        public Task<string> SendAsync(MimeMessage m, string s, IReadOnlyList<string> r, CancellationToken ct)
        {
            Count++;
            return Task.FromResult("ok");
        }
    }

    /// <summary>Remembers what the client (our sender) said, so we can see which AUTH it used.</summary>
    private sealed class ClientLines : IProtocolLogger
    {
        public List<string> Lines { get; } = [];
        public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }
        public void LogConnect(Uri uri) { }
        public void LogClient(byte[] buffer, int offset, int count) => Lines.Add(Encoding.UTF8.GetString(buffer, offset, count).TrimEnd());
        public void LogServer(byte[] buffer, int offset, int count) { }
        public void Dispose() { }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    // An upstream that offers AUTH PLAIN LOGIN only (what our own listener offers).
    private static (SmtpListenerHost Host, Recorder Rec, int Port) Upstream()
    {
        var port = FreePort();
        var c = new RelayConfig();
        c.Listen.Addresses = ["127.0.0.1"];
        c.Listen.Plain = new ListenerConfig { Enabled = true, Port = port };
        c.Listen.StartTls.Enabled = false;
        c.Listen.ImplicitTls.Enabled = false;
        c.AllowedClients = ["127.0.0.1"];
        c.Rewrite.RewriteEnvelopeSender = false;
        c.Rewrite.RewriteFromHeader = false;
        var rec = new Recorder();
        var host = new SmtpListenerHost(new ConfigHolder(c), () => rec, NullLoggerFactory.Instance);
        host.Start();
        return (host, rec, port);
    }

    private static SmtpSender Sender(int port, UpstreamAuth auth, ClientLines? lines = null, string user = "scanuser") =>
        new(new SmtpUpstreamConfig
        {
            Host = "127.0.0.1", Port = port, Security = UpstreamSecurity.None,
            Username = user, Password = "pw", AuthMechanism = auth,
        }, TimeSpan.FromSeconds(5), NullLogger.Instance, lines);

    private static MimeMessage Mail()
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("a@b.c"));
        m.To.Add(MailboxAddress.Parse("bob@example.org"));
        m.Subject = "s";
        m.Body = new TextPart("plain") { Text = "x" };
        return m;
    }

    [Theory]
    [InlineData(UpstreamAuth.Plain, "AUTH PLAIN")]
    [InlineData(UpstreamAuth.Login, "AUTH LOGIN")]
    public async Task Explicit_mechanism_is_the_one_used(UpstreamAuth auth, string expected)
    {
        var (host, rec, port) = Upstream();
        await using var _h = host;
        var lines = new ClientLines();

        await Sender(port, auth, lines).SendAsync(Mail(), "a@b.c", ["bob@example.org"], default);

        Assert.Equal(1, rec.Count);
        Assert.Contains(lines.Lines, l => l.StartsWith(expected));
        // and it did not use the other one
        var other = auth == UpstreamAuth.Plain ? "AUTH LOGIN" : "AUTH PLAIN";
        Assert.DoesNotContain(lines.Lines, l => l.StartsWith(other));
    }

    [Fact]
    public async Task Auto_authenticates_with_whatever_the_server_offers()
    {
        var (host, rec, port) = Upstream();
        await using var _h = host;
        await Sender(port, UpstreamAuth.Auto).SendAsync(Mail(), "a@b.c", ["bob@example.org"], default);
        Assert.Equal(1, rec.Count);
    }

    [Theory]
    [InlineData(UpstreamAuth.Ntlm, "NTLM")]
    [InlineData(UpstreamAuth.CramMd5, "CRAM-MD5")]
    [InlineData(UpstreamAuth.ScramSha256, "SCRAM-SHA-256")]
    public async Task Mechanism_the_server_does_not_offer_gives_a_clear_5xx(UpstreamAuth auth, string name)
    {
        var (host, rec, port) = Upstream();
        await using var _h = host;

        var ex = await Assert.ThrowsAsync<UpstreamException>(() =>
            Sender(port, auth).SendAsync(Mail(), "a@b.c", ["bob@example.org"], default));

        Assert.Equal(535, ex.Code);
        Assert.Contains($"does not offer {name}", ex.Text);
        Assert.Contains("PLAIN", ex.Text);   // tells you what it does offer
        Assert.Equal(0, rec.Count);
    }

    [Fact]
    public void Mechanism_names_match_what_servers_advertise()
    {
        Assert.Equal("NTLM", SmtpSender.MechanismName(UpstreamAuth.Ntlm));
        Assert.Equal("CRAM-MD5", SmtpSender.MechanismName(UpstreamAuth.CramMd5));
        Assert.Equal("DIGEST-MD5", SmtpSender.MechanismName(UpstreamAuth.DigestMd5));
        Assert.Equal("SCRAM-SHA-1", SmtpSender.MechanismName(UpstreamAuth.ScramSha1));
        Assert.Equal("SCRAM-SHA-256", SmtpSender.MechanismName(UpstreamAuth.ScramSha256));
        Assert.Throws<ArgumentOutOfRangeException>(() => SmtpSender.MechanismName(UpstreamAuth.Auto));
    }

    [Theory]
    [InlineData(UpstreamAuth.Plain, "PLAIN")]
    [InlineData(UpstreamAuth.Login, "LOGIN")]
    [InlineData(UpstreamAuth.CramMd5, "CRAM-MD5")]
    [InlineData(UpstreamAuth.DigestMd5, "DIGEST-MD5")]
    [InlineData(UpstreamAuth.Ntlm, "NTLM")]
    [InlineData(UpstreamAuth.ScramSha1, "SCRAM-SHA-1")]
    [InlineData(UpstreamAuth.ScramSha256, "SCRAM-SHA-256")]
    public void Each_choice_builds_the_matching_sasl_mechanism(UpstreamAuth auth, string saslName)
    {
        var m = SmtpSender.CreateMechanism(new SmtpUpstreamConfig { Username = "u", Password = "p", AuthMechanism = auth });
        Assert.Equal(saslName, m.MechanismName);
    }

    [Fact]
    public void Ntlm_accepts_a_domain_qualified_username()
    {
        var m = SmtpSender.CreateMechanism(new SmtpUpstreamConfig { Username = @"CORP\jsmith", Password = "p", AuthMechanism = UpstreamAuth.Ntlm });
        Assert.Equal("NTLM", m.MechanismName);
        Assert.Equal("jsmith", m.Credentials.UserName);
        Assert.Equal("CORP", m.Credentials.Domain);
    }

    [Fact]
    public void Config_defaults_to_Auto_and_reads_names_from_json()
    {
        Assert.Equal(UpstreamAuth.Auto, new SmtpUpstreamConfig().AuthMechanism);
        Assert.Contains("\"AuthMechanism\": \"Auto\"", JsonSerializer.Serialize(new RelayConfig(), ConfigLoader.JsonOptions));

        var path = Path.Combine(Path.GetTempPath(), $"relay-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{ "Upstream": { "Smtp": { "AuthMechanism": "ntlm" } } }""");
            Assert.Equal(UpstreamAuth.Ntlm, ConfigLoader.Load(path).Upstream.Smtp.AuthMechanism);

            File.WriteAllText(path, """{ "Upstream": { "Smtp": { "AuthMechanism": "Kerberos" } } }""");
            Assert.ThrowsAny<JsonException>(() => ConfigLoader.Load(path));
        }
        finally { File.Delete(path); }
    }
}
