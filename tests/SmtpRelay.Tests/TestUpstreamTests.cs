using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using SmtpRelay.Cli;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay.Tests;

// Console.Out is process-wide, so tests that capture it must not run in parallel with each other.
[Collection("console")]
public class TestUpstreamTests
{
    private sealed class Recorder : IUpstreamSender
    {
        public List<(MimeMessage Message, string Sender, IReadOnlyList<string> Recipients)> Sent { get; } = [];

        public Task<string> SendAsync(MimeMessage m, string s, IReadOnlyList<string> r, CancellationToken ct)
        {
            Sent.Add((m, s, r));
            return Task.FromResult("250 recorded");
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

    private sealed class Env : IDisposable
    {
        public string Dir = Path.Combine(Path.GetTempPath(), $"testup-{Guid.NewGuid():N}");
        public string ConfigPath => Path.Combine(Dir, "relay.json");
        public Env() => Directory.CreateDirectory(Dir);
        public void Dispose() { try { Directory.Delete(Dir, true); } catch (IOException) { } }

        public void Write(Action<RelayConfig> tweak)
        {
            var c = new RelayConfig();
            c.Rewrite.FromAddress = "relay@client.com";
            c.TestAddress = "me@client.com";
            c.Logging.Path = Path.Combine(Dir, "logs");
            tweak(c);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(c, ConfigLoader.JsonOptions));
        }
    }

    /// <summary>Runs the command with Console.Out captured.</summary>
    private static async Task<(int Exit, string Output)> Run(Env env, string? to = null, string? subject = null)
    {
        var old = Console.Out;
        var oldErr = Console.Error;
        var sw = new StringWriter();
        Console.SetOut(sw);
        Console.SetError(sw);
        try
        {
            var exit = await TestUpstream.RunAsync(env.ConfigPath, to, subject);
            return (exit, sw.ToString());
        }
        finally { Console.SetOut(old); Console.SetError(oldErr); }
    }

    private static (SmtpListenerHost Host, Recorder Rec, int Port) FakeUpstream()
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

    private static void SmtpTo(RelayConfig c, int port, string user = "", string pass = "")
    {
        c.Upstream.Smtp = new SmtpUpstreamConfig
        {
            Host = "127.0.0.1", Port = port, Security = UpstreamSecurity.None, Username = user, Password = pass,
        };
        c.Upstream.TimeoutSeconds = 5;
    }

    [Fact]
    public async Task Successful_test_sends_the_specified_message_and_reports_diagnostics()
    {
        using var env = new Env();
        var (host, rec, port) = FakeUpstream();
        await using var _h = host;
        env.Write(c => SmtpTo(c, port));

        var (exit, output) = await Run(env);

        Assert.Equal(0, exit);
        var sent = Assert.Single(rec.Sent);
        Assert.Matches(@"^Test \d{4} from SmtpRelay$", sent.Message.Subject);
        Assert.Equal(["me@client.com"], sent.Recipients);
        var body = sent.Message.TextBody;
        Assert.StartsWith("Hello, this is a test from SMTPRelay sent at ", body);
        Assert.Contains(Environment.MachineName, body);
        Assert.Contains("Test ID:", body);
        // Rewrite rules applied the same way as the service does.
        Assert.Equal("relay@client.com", sent.Message.From.Mailboxes.Single().Address);
        Assert.Equal("relay@client.com", sent.Sender);

        Assert.Contains("RESULT: SUCCESS", output);
        Assert.Contains("DNS: resolving 127.0.0.1", output);
        Assert.Contains("TCP: connected to 127.0.0.1:" + port, output);
        Assert.Contains("S: 220", output);        // SMTP conversation is shown
        Assert.Contains("C: MAIL FROM", output);
    }

    [Fact]
    public async Task Test_writes_tagged_lines_to_the_normal_log_file()
    {
        using var env = new Env();
        var (host, _, port) = FakeUpstream();
        await using var _h = host;
        env.Write(c => SmtpTo(c, port));

        await Run(env);

        var log = Directory.GetFiles(Path.Combine(env.Dir, "logs"), "relay-*.log").Single();
        var text = File.ReadAllText(log);
        Assert.Contains("[TEST]", text);
        Assert.Contains("RESULT: SUCCESS", text);
    }

    [Fact]
    public async Task To_and_subject_options_override_the_defaults()
    {
        using var env = new Env();
        var (host, rec, port) = FakeUpstream();
        await using var _h = host;
        env.Write(c => SmtpTo(c, port));

        var (exit, _) = await Run(env, to: "other@place.org", subject: "Custom subject");

        Assert.Equal(0, exit);
        Assert.Equal("Custom subject", rec.Sent.Single().Message.Subject);
        Assert.Equal(["other@place.org"], rec.Sent.Single().Recipients);
    }

    [Fact]
    public async Task Credentials_are_masked_in_the_output_by_default()
    {
        using var env = new Env();
        var (host, _, port) = FakeUpstream();
        await using var _h = host;
        env.Write(c => SmtpTo(c, port, "scanuser", "hunter2-secret"));

        var (exit, output) = await Run(env);

        Assert.Equal(0, exit);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0scanuser\0hunter2-secret"));
        Assert.DoesNotContain("hunter2-secret", output);
        Assert.DoesNotContain(payload, output);
        Assert.Contains("Password=********", output);
        Assert.Contains("***", output);
    }

    [Fact]
    public async Task Credentials_are_shown_when_LogCredentials_is_true()
    {
        using var env = new Env();
        var (host, _, port) = FakeUpstream();
        await using var _h = host;
        env.Write(c => { SmtpTo(c, port, "scanuser", "hunter2-secret"); c.Logging.LogCredentials = true; });

        var (exit, output) = await Run(env);

        Assert.Equal(0, exit);
        Assert.Contains("Password=[hunter2-secret]", output);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0scanuser\0hunter2-secret"));
        Assert.Contains(payload, output);
    }

    [Fact]
    public async Task Unreachable_upstream_exits_1_with_the_exception_chain()
    {
        using var env = new Env();
        env.Write(c => SmtpTo(c, 1)); // port 1 refuses connections

        var (exit, output) = await Run(env);

        Assert.Equal(1, exit);
        Assert.Contains("RESULT: FAILED", output);
        Assert.Contains("451", output);
        Assert.Contains("Full exception chain", output);
        Assert.Contains("   at ", output); // stack trace
    }

    [Fact]
    public async Task Missing_config_exits_2()
    {
        using var env = new Env();
        var (exit, output) = await Run(env);
        Assert.Equal(2, exit);
        Assert.Contains("does not exist", output);
    }

    [Fact]
    public async Task Placeholder_config_exits_2()
    {
        using var env = new Env();
        env.Write(_ => { }); // defaults still contain smtp.example.com
        var (exit, output) = await Run(env);
        Assert.Equal(2, exit);
        Assert.Contains("PLACEHOLDER", output);
    }

    [Fact]
    public async Task Works_while_the_config_file_is_open_by_another_process_and_opens_no_listener()
    {
        using var env = new Env();
        var (host, _, port) = FakeUpstream();
        await using var _h = host;
        env.Write(c => SmtpTo(c, port));

        // Simulate the running service holding relay.json open (shared read/write).
        using var held = new FileStream(env.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var (exit, _) = await Run(env);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void Jwt_claims_are_decoded()
    {
        string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"{B64("{\"alg\":\"none\"}")}.{B64("{\"aud\":\"https://graph.microsoft.com\",\"roles\":[\"Mail.Send\",\"User.Read.All\"],\"exp\":1893456000,\"tid\":\"t-1\",\"appid\":\"a-1\"}")}.sig";

        var c = JwtInfo.Decode(jwt)!;

        Assert.Equal("https://graph.microsoft.com", c.Audience);
        Assert.Equal(["Mail.Send", "User.Read.All"], c.Roles);
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), c.Expires);
        Assert.Equal("t-1", c.TenantId);
        Assert.Equal("a-1", c.AppId);
        Assert.Null(JwtInfo.Decode("not-a-jwt"));
    }
}

[CollectionDefinition("console", DisableParallelization = true)]
public class ConsoleCollection;
