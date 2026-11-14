using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpRelay.Certificates;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

public class CertificateTests
{
    private static string TempConfig()
    {
        var path = Path.Combine(Path.GetTempPath(), $"relay-{Guid.NewGuid():N}.json");
        ConfigLoader.WriteDefault(path);
        return path;
    }

    [Fact]
    public void Generated_cert_has_expected_names_key_validity_and_usage()
    {
        var g = CertificateGenerator.Generate(["myhost", "myhost.corp.local", "localhost"], ["192.168.1.10"], 10);
        var cert = g.Certificate;

        Assert.Equal(2048, cert.GetRSAPublicKey()!.KeySize);
        Assert.True(cert.HasPrivateKey);
        Assert.InRange((cert.NotAfter - DateTime.Now).TotalDays, 3649, 3655);

        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains("myhost.corp.local", san.EnumerateDnsNames());
        Assert.Contains(IPAddress.Parse("127.0.0.1"), san.EnumerateIPAddresses());
        Assert.Contains(IPAddress.Parse("192.168.1.10"), san.EnumerateIPAddresses());
        Assert.Contains("1.3.6.1.5.5.7.3.1", cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Select(o => o.Value));

        Assert.Equal(cert.Thumbprint, g.Thumbprint);
        Assert.Equal(32, g.PfxPassword.Length);
    }

    [Fact]
    public void Ip_addresses_passed_as_hosts_go_to_the_ip_list()
    {
        var g = CertificateGenerator.Generate(["10.1.2.3", "box"], [], 1);
        Assert.Contains("10.1.2.3", g.Ips);
        Assert.Equal(["box"], g.Hosts);
    }

    [Fact]
    public void Default_hosts_include_machine_name_and_localhost() =>
        Assert.Contains("localhost", CertificateGenerator.DefaultHosts());

    [Fact]
    public void Writing_to_config_preserves_everything_else()
    {
        var path = TempConfig();
        try
        {
            var before = ConfigLoader.Load(path);
            before.TestAddress = "keep@me.net";
            before.Upstream.Smtp.Host = "smtp.keep.net";
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(before, ConfigLoader.JsonOptions));

            var g = CertificateGenerator.Generate(["h"], [], 2);
            CertificateService.WriteToConfigFile(path, g);

            var after = ConfigLoader.Load(path);
            Assert.Equal("keep@me.net", after.TestAddress);
            Assert.Equal("smtp.keep.net", after.Upstream.Smtp.Host);
            Assert.Equal(g.Thumbprint, after.Certificate.Thumbprint);
            Assert.Equal(g.Expires, after.Certificate.Expires);
            Assert.Equal(["h"], after.Certificate.Hosts);
            // The stored PFX opens with the stored password.
            Assert.Equal(g.Thumbprint, ConfigCertificateFactory.Load(after.Certificate).Thumbprint);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void First_start_with_empty_certificate_generates_and_saves_one()
    {
        var path = TempConfig();
        try
        {
            var config = ConfigLoader.Load(path);
            Assert.Empty(config.Certificate.PfxBase64);

            var made = CertificateService.EnsureCertificate(path, config, NullLogger.Instance);

            Assert.NotNull(made);
            Assert.NotEmpty(config.Certificate.PfxBase64);
            Assert.NotEmpty(ConfigLoader.Load(path).Certificate.PfxBase64);
            // Second call does nothing.
            Assert.Null(CertificateService.EnsureCertificate(path, config, NullLogger.Instance));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void No_certificate_generated_when_no_tls_listener_is_enabled()
    {
        var path = TempConfig();
        try
        {
            var config = ConfigLoader.Load(path);
            config.Listen.StartTls.Enabled = false;
            config.Listen.ImplicitTls.Enabled = false;
            Assert.Null(CertificateService.EnsureCertificate(path, config, NullLogger.Instance));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Expiry_warnings()
    {
        var c = new CertificateConfig { Expires = "2027-01-31" };
        Assert.Equal(CertExpiryState.Ok, CertificateService.CheckExpiry(c, new DateOnly(2026, 11, 13)).State);
        Assert.Equal(CertExpiryState.ExpiringSoon, CertificateService.CheckExpiry(c, new DateOnly(2027, 1, 1)).State);
        Assert.Equal(CertExpiryState.Expired, CertificateService.CheckExpiry(c, new DateOnly(2027, 2, 1)).State);
        Assert.Equal(CertExpiryState.None, CertificateService.CheckExpiry(new CertificateConfig(), new DateOnly(2027, 2, 1)).State);
    }

    // --- Real TLS sessions against the listeners ---

    private sealed class FakeUpstream : IUpstreamSender
    {
        public int Count;
        public Task<string> SendAsync(MimeMessage m, string s, IReadOnlyList<string> r, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult("ok");
        }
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
        m.Subject = "tls";
        m.Body = new TextPart("plain") { Text = "hi" };
        return m;
    }

    private static (SmtpListenerHost Host, FakeUpstream Up, int Starttls, int Implicit, string Thumb) StartTlsHost()
    {
        var g = CertificateGenerator.Generate(["localhost"], [], 1);
        var c = new RelayConfig();
        c.Listen.Addresses = ["127.0.0.1"];
        c.Listen.Plain.Enabled = false;
        c.Listen.StartTls = new ListenerConfig { Enabled = true, Port = FreePort() };
        c.Listen.ImplicitTls = new ListenerConfig { Enabled = true, Port = FreePort() };
        c.AllowedClients = ["127.0.0.1"];
        c.Rewrite.FromAddress = "relay@client.com";
        c.Certificate = new CertificateConfig { PfxBase64 = g.PfxBase64, PfxPassword = g.PfxPassword, Thumbprint = g.Thumbprint };
        var up = new FakeUpstream();
        var host = new SmtpListenerHost(new ConfigHolder(c), () => up, NullLoggerFactory.Instance);
        host.Start();
        return (host, up, c.Listen.StartTls.Port, c.Listen.ImplicitTls.Port, g.Thumbprint);
    }

    [Fact]
    public async Task Port_587_style_starttls_delivers_and_presents_the_configured_certificate()
    {
        var (host, up, port, _, thumb) = StartTlsHost();
        await using var _h = host;

        string? seen = null;
        using var client = new SmtpClient();
        client.ServerCertificateValidationCallback = (_, cert, _, _) => { seen = ((X509Certificate2)new X509Certificate2(cert!)).Thumbprint; return true; };
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.StartTls);
        Assert.True(client.IsSecure);
        await client.SendAsync(FormatOptions.Default, Mail());
        await client.DisconnectAsync(true);

        Assert.Equal(thumb, seen);
        Assert.Equal(1, up.Count);
    }

    [Fact]
    public async Task Port_465_style_implicit_tls_delivers()
    {
        var (host, up, _, port, _) = StartTlsHost();
        await using var _h = host;

        using var client = new SmtpClient();
        client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.SslOnConnect);
        await client.AuthenticateAsync("any", "thing");
        await client.SendAsync(FormatOptions.Default, Mail());
        await client.DisconnectAsync(true);

        Assert.Equal(1, up.Count);
    }

    [Fact]
    public async Task Untrusted_self_signed_cert_is_rejected_by_a_strict_client()
    {
        var (host, _, port, _, _) = StartTlsHost();
        await using var _h = host;

        using var client = new SmtpClient(); // default validation: not in any trust store
        await Assert.ThrowsAsync<SslHandshakeException>(() => client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.StartTls));
    }
}
