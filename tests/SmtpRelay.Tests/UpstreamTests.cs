using System.Net;
using System.Text;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

public class UpstreamTests
{
    private sealed class FakeTokens : ITokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken ct) => Task.FromResult("tok123");
    }

    private sealed class FakeHandler(HttpStatusCode status, string body = "") : HttpMessageHandler
    {
        public int Calls;
        public HttpRequestMessage? Request;
        public string? RequestBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Request = request;
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var resp = new HttpResponseMessage(status) { Content = new StringContent(body) };
            resp.Headers.Add("request-id", "rid-1");
            return resp;
        }
    }

    private static MimeMessage Msg(string body = "hello")
    {
        var m = new MimeMessage();
        m.From.Add(MailboxAddress.Parse("relay@client.com"));
        m.To.Add(MailboxAddress.Parse("bob@example.org"));
        m.Subject = "s";
        m.Body = new TextPart("plain") { Text = body };
        return m;
    }

    private static GraphSender Graph(FakeHandler h) =>
        new(new GraphUpstreamConfig { Mailbox = "relay@client.com" }, new FakeTokens(), new HttpClient(h),
            TimeSpan.FromSeconds(5), NullLogger.Instance);

    [Fact]
    public async Task Graph_posts_base64_mime_as_text_plain_with_bearer_token()
    {
        var h = new FakeHandler(HttpStatusCode.Accepted);
        var result = await Graph(h).SendAsync(Msg(), "relay@client.com", ["bob@example.org"], default);

        Assert.Contains("Accepted", result);
        Assert.Equal("https://graph.microsoft.com/v1.0/users/relay%40client.com/sendMail", h.Request!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", h.Request.Headers.Authorization!.Scheme);
        Assert.Equal("tok123", h.Request.Headers.Authorization.Parameter);
        Assert.Equal("text/plain", h.Request.Content!.Headers.ContentType!.MediaType);
        var mime = Encoding.UTF8.GetString(Convert.FromBase64String(h.RequestBody!));
        Assert.Contains("Subject: s", mime);
    }

    [Fact]
    public async Task Graph_message_over_4MB_gets_552_without_calling_graph()
    {
        var h = new FakeHandler(HttpStatusCode.Accepted);
        var ex = await Assert.ThrowsAsync<UpstreamException>(() =>
            Graph(h).SendAsync(Msg(new string('x', 4_000_000)), "a@b.c", ["bob@example.org"], default));
        Assert.Equal(552, ex.Code);
        Assert.Equal(0, h.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, 535)]
    [InlineData(HttpStatusCode.BadRequest, 554)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, 552)]
    [InlineData(HttpStatusCode.TooManyRequests, 451)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 451)]
    public async Task Graph_errors_map_to_smtp_codes_and_include_graph_text(HttpStatusCode status, int expected)
    {
        var h = new FakeHandler(status, """{"error":{"code":"ErrorAccessDenied","message":"Access is denied."}}""");
        var ex = await Assert.ThrowsAsync<UpstreamException>(() =>
            Graph(h).SendAsync(Msg(), "a@b.c", ["bob@example.org"], default));
        Assert.Equal(expected, ex.Code);
        Assert.Contains("Access is denied.", ex.Text);
    }

    [Fact]
    public async Task Graph_adds_envelope_only_recipients_as_bcc()
    {
        var h = new FakeHandler(HttpStatusCode.Accepted);
        await Graph(h).SendAsync(Msg(), "a@b.c", ["bob@example.org", "secret@example.org"], default);
        var mime = Encoding.UTF8.GetString(Convert.FromBase64String(h.RequestBody!));
        Assert.Contains("Bcc: secret@example.org", mime);
        Assert.DoesNotContain("Bcc: bob@example.org", mime);
    }

    [Fact]
    public void Network_and_timeout_failures_map_to_451()
    {
        Assert.Equal(451, UpstreamErrors.Map(new System.Net.Sockets.SocketException()).Code);
        Assert.Equal(451, UpstreamErrors.Map(new IOException("reset")).Code);
        Assert.Equal(451, UpstreamErrors.Map(new TimeoutException()).Code);
        Assert.Equal(451, UpstreamErrors.Map(new MailKit.Security.SslHandshakeException("bad cert")).Code);
    }

    [Fact]
    public void Auth_failure_maps_to_5xx_with_upstream_text()
    {
        var m = UpstreamErrors.Map(new MailKit.Security.AuthenticationException("535 5.7.8 Bad credentials"));
        Assert.Equal(535, m.Code);
        Assert.Contains("Bad credentials", m.Text);
    }

    [Fact]
    public void Reply_text_is_single_line_and_bounded()
    {
        var t = UpstreamErrors.Sanitize("line one\r\nline two\t" + new string('z', 1000));
        Assert.DoesNotContain('\n', t);
        Assert.DoesNotContain('\r', t);
        Assert.StartsWith("line one line two", t);
        Assert.True(t.Length <= UpstreamErrors.MaxTextLength);
    }

    [Fact]
    public async Task Unreachable_upstream_gives_451_quickly()
    {
        // Port 1 on loopback refuses connections.
        var sender = new SmtpSender(new SmtpUpstreamConfig { Host = "127.0.0.1", Port = 1, Security = UpstreamSecurity.None, Username = "" },
            TimeSpan.FromSeconds(5), NullLogger.Instance);
        var ex = await Assert.ThrowsAsync<UpstreamException>(() =>
            sender.SendAsync(Msg(), "a@b.c", ["bob@example.org"], default));
        Assert.Equal(451, ex.Code);
    }

    [Fact]
    public void Security_mapping()
    {
        Assert.Equal(MailKit.Security.SecureSocketOptions.SslOnConnect, SmtpSender.MapSecurity(UpstreamSecurity.SslOnConnect));
        Assert.Equal(MailKit.Security.SecureSocketOptions.StartTlsWhenAvailable, SmtpSender.MapSecurity(UpstreamSecurity.StartTlsWhenAvailable));
    }

    [Fact]
    public void Secret_expiry_states()
    {
        var cfg = new UpstreamConfig { Mode = UpstreamMode.Graph };
        cfg.Graph.SecretExpires = "2027-01-31";
        Assert.Equal(SecretExpiryState.Ok, SecretExpiry.Check(cfg, new DateOnly(2026, 11, 13)).State);
        Assert.Equal(SecretExpiryState.ExpiringSoon, SecretExpiry.Check(cfg, new DateOnly(2027, 1, 10)).State);
        Assert.Equal(SecretExpiryState.Expired, SecretExpiry.Check(cfg, new DateOnly(2027, 2, 1)).State);
        Assert.Equal(SecretExpiryState.NotApplicable, SecretExpiry.Check(new UpstreamConfig { Mode = UpstreamMode.Smtp }, new DateOnly(2027, 2, 1)).State);
    }
}
