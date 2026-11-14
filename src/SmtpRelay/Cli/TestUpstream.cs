using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Identity.Client;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Forwarding;
using SmtpRelay.Logging;
using SmtpRelay.Upstream;

namespace SmtpRelay.Cli;

/// <summary>
/// --test-upstream (spec 8.1). Opens no listening ports, only reads relay.json (shared, read-only),
/// and uses the same sender and rewrite code as the service.
/// Exit codes: 0 success, 1 failure, 2 config missing or invalid.
/// </summary>
public static class TestUpstream
{
    public static async Task<int> RunAsync(string configPath, string? to, string? subject)
    {
        // ---- Config ----
        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine($"ERROR: {configPath} does not exist. Run the exe with no arguments to create a default.");
            return 2;
        }
        RelayConfig cfg;
        try { cfg = ConfigLoader.Load(configPath); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: relay.json could not be read: {ex.Message}");
            return 2;
        }
        var validation = ConfigValidator.Validate(cfg);
        if (!validation.IsValid)
        {
            foreach (var e in validation.Errors) Console.Error.WriteLine($"ERROR:       {e}");
            foreach (var p in validation.Placeholders) Console.Error.WriteLine($"PLACEHOLDER: {p}");
            Console.Error.WriteLine("relay.json is not ready. Fix the problems above (see --validate-config).");
            return 2;
        }
        var recipient = string.IsNullOrWhiteSpace(to) ? cfg.TestAddress : to.Trim();
        if (!recipient.Contains('@') || recipient.Contains(' '))
        {
            Console.Error.WriteLine($"ERROR: '{recipient}' is not a valid email address.");
            return 2;
        }

        // ---- Logging: console (verbose) plus the normal log file, tagged [TEST] ----
        using var fileWriter = new FileLogWriter(cfg.Logging.Path, cfg.Logging.RetentionDays);
        var console = new TestConsole();
        using var factory = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(new ConsoleVerboseProvider(console)); // sender log lines -> console
            b.AddProvider(new FileLoggerProvider(fileWriter, LogLevel.Debug)); // everything -> log file
        });
        console.FileLogger = factory.CreateLogger(TestConsole.FileCategory);
        var senderLogger = factory.CreateLogger("Upstream");
        // Every file line is tagged [TEST] through the session scope.
        using var scope = factory.CreateLogger("TEST").BeginScope(new SessionScope("TEST", "-", "-"));

        var reveal = cfg.Logging.LogCredentials;
        var testId = Guid.NewGuid().ToString("N")[..8];
        var number = Random.Shared.Next(1000, 10000);
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";

        console.Info($"SmtpRelay {version} --test-upstream  (test id {testId})");
        console.Info($"Config file: {configPath}");
        console.Info($"Mode: {cfg.Upstream.Mode}   Timeout: {cfg.Upstream.TimeoutSeconds} s   Recipient: {recipient}");
        PrintEffectiveSettings(console, cfg, reveal);
        console.Info("No listener ports are opened by this test; relay.json is only read.");

        // ---- Build the test message and apply the same rewrite rules as the service ----
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("SmtpRelay Test", "test@smtprelay.local"));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = string.IsNullOrWhiteSpace(subject) ? $"Test {number} from SmtpRelay" : subject;
        var now = DateTime.Now;
        message.Body = new TextPart("plain")
        {
            Text = $"Hello, this is a test from SMTPRelay sent at {now:yyyy-MM-dd HH:mm:ss}\r\n\r\n" +
                   $"Machine:   {Environment.MachineName}\r\n" +
                   $"Version:   {version}\r\n" +
                   $"Mode:      {cfg.Upstream.Mode}\r\n" +
                   $"Upstream:  {UpstreamHost(cfg)}\r\n" +
                   $"UTC time:  {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}\r\n" +
                   $"Test ID:   {testId}\r\n",
        };
        var rewrite = MessageRewriter.Rewrite(message, "test@smtprelay.local", cfg.Rewrite);
        console.Info($"Message: Subject='{message.Subject}'  envelope sender <{rewrite.EnvelopeSender}>  From {message.From}");
        console.Info($"Rewrites applied: {(rewrite.Applied.Count == 0 ? "(none)" : string.Join(", ", rewrite.Applied))}");

        // ---- Network diagnostics ----
        var timeout = TimeSpan.FromSeconds(cfg.Upstream.TimeoutSeconds);
        foreach (var (host, port) in ProbeTargets(cfg))
            await ProbeAsync(console, host, port, timeout);

        // ---- Token (OAuth2 / Graph) ----
        ITokenProvider? tokens = null;
        if (cfg.Upstream.Mode != UpstreamMode.Smtp)
        {
            tokens = await AcquireTokenAsync(console, cfg);
            if (tokens is null)
            {
                console.Error("RESULT: FAILED (could not get an access token).");
                return 1;
            }
        }

        // ---- Send via the real sender ----
        var sw = Stopwatch.StartNew();
        try
        {
            var sender = UpstreamSenderFactory.Create(cfg.Upstream, senderLogger,
                new ConsoleProtocolLogger(console, reveal),
                new HttpClient(new LoggingHandler(console, new HttpClientHandler())),
                tokens, new SmtpHooks(c => OnCreated(console, c), c => OnConnected(console, c)), () => reveal);
            var response = await sender.SendAsync(message, rewrite.EnvelopeSender, [recipient], CancellationToken.None);
            console.Ok($"RESULT: SUCCESS in {sw.ElapsedMilliseconds} ms. Upstream said: {response}");
            console.Ok($"Look for \"{message.Subject}\" (test id {testId}) in the mailbox of {recipient}.");
            return 0;
        }
        catch (Exception ex)
        {
            console.Error($"RESULT: FAILED after {sw.ElapsedMilliseconds} ms.");
            if (ex is UpstreamException ue)
                console.Error($"The relay would answer its client: {ue.Code} {ue.Text}");
            console.Error("Full exception chain:");
            foreach (var line in ex.ToString().Split('\n')) console.Error("  " + line.TrimEnd('\r'));
            return 1;
        }
    }

    // ---------- helpers ----------

    private static string UpstreamHost(RelayConfig c) => c.Upstream.Mode switch
    {
        UpstreamMode.Smtp => $"{c.Upstream.Smtp.Host}:{c.Upstream.Smtp.Port}",
        UpstreamMode.SmtpOAuth2 => $"{c.Upstream.SmtpOAuth2.Host}:{c.Upstream.SmtpOAuth2.Port}",
        _ => "graph.microsoft.com:443",
    };

    private static IEnumerable<(string Host, int Port)> ProbeTargets(RelayConfig c)
    {
        switch (c.Upstream.Mode)
        {
            case UpstreamMode.Smtp: yield return (c.Upstream.Smtp.Host, c.Upstream.Smtp.Port); break;
            case UpstreamMode.SmtpOAuth2:
                yield return ("login.microsoftonline.com", 443);
                yield return (c.Upstream.SmtpOAuth2.Host, c.Upstream.SmtpOAuth2.Port);
                break;
            default:
                yield return ("login.microsoftonline.com", 443);
                yield return ("graph.microsoft.com", 443);
                break;
        }
    }

    private static void PrintEffectiveSettings(TestConsole con, RelayConfig c, bool reveal)
    {
        var u = c.Upstream;
        con.Info("Effective upstream settings" + (reveal ? " (secrets shown: LogCredentials is true)" : " (secrets masked)") + ":");
        switch (u.Mode)
        {
            case UpstreamMode.Smtp:
                con.Detail($"Host={u.Smtp.Host} Port={u.Smtp.Port} Security={u.Smtp.Security} SkipCertificateValidation={u.Smtp.SkipCertificateValidation}");
                con.Detail($"Username={(string.IsNullOrEmpty(u.Smtp.Username) ? "(none: no authentication)" : u.Smtp.Username)} Password={(reveal ? $"[{u.Smtp.Password}]" : TestConsole.Mask(u.Smtp.Password, false))} AuthMechanism={u.Smtp.AuthMechanism}");
                break;
            case UpstreamMode.SmtpOAuth2:
                con.Detail($"Host={u.SmtpOAuth2.Host} Port={u.SmtpOAuth2.Port} Mailbox={u.SmtpOAuth2.Mailbox}");
                con.Detail($"TenantId={u.SmtpOAuth2.TenantId} ClientId={u.SmtpOAuth2.ClientId} ClientSecret={TestConsole.Mask(u.SmtpOAuth2.ClientSecret, reveal)} SecretExpires={u.SmtpOAuth2.SecretExpires}");
                break;
            case UpstreamMode.Graph:
                con.Detail($"Mailbox={u.Graph.Mailbox} SaveToSentItems={u.Graph.SaveToSentItems}");
                con.Detail($"TenantId={u.Graph.TenantId} ClientId={u.Graph.ClientId} ClientSecret={TestConsole.Mask(u.Graph.ClientSecret, reveal)} SecretExpires={u.Graph.SecretExpires}");
                break;
        }
        con.Detail($"Rewrite.FromAddress={c.Rewrite.FromAddress}");
        var expiry = SecretExpiry.Check(u, DateOnly.FromDateTime(DateTime.Now));
        if (expiry.State is SecretExpiryState.Expired) con.Error(expiry.Message);
        else if (expiry.State is SecretExpiryState.ExpiringSoon) con.Warn(expiry.Message);
        else if (expiry.State is SecretExpiryState.Ok) con.Detail(expiry.Message);
    }

    /// <summary>Shows an IPv4-mapped IPv6 endpoint (::ffff:1.2.3.4) as plain IPv4.</summary>
    private static string Plain(EndPoint? ep) => ep is IPEndPoint ip && ip.Address.IsIPv4MappedToIPv6
        ? new IPEndPoint(ip.Address.MapToIPv4(), ip.Port).ToString()
        : ep?.ToString() ?? "?";

    private static async Task ProbeAsync(TestConsole con, string host, int port, TimeSpan timeout)
    {
        con.Info($"DNS: resolving {host} ...");
        IPAddress[] addresses;
        var sw = Stopwatch.StartNew();
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host);
            con.Ok($"DNS: {host} -> {string.Join(", ", addresses.Select(a => a.ToString()))} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            con.Error($"DNS: could not resolve {host}: {ex.Message}");
            return;
        }

        con.Info($"TCP: connecting to {host}:{port} ...");
        sw.Restart();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(addresses, port, cts.Token);
            con.Ok($"TCP: connected to {Plain(tcp.Client.RemoteEndPoint)} from {Plain(tcp.Client.LocalEndPoint)} in {sw.ElapsedMilliseconds} ms");
        }
        catch (OperationCanceledException)
        {
            con.Error($"TCP: no connection to {host}:{port} within {timeout.TotalSeconds:0} s (firewall or wrong port?)");
        }
        catch (Exception ex)
        {
            con.Error($"TCP: connect to {host}:{port} failed after {sw.ElapsedMilliseconds} ms: {ex.Message}");
        }
    }

    private static async Task<ITokenProvider?> AcquireTokenAsync(TestConsole con, RelayConfig cfg)
    {
        var smtp = cfg.Upstream.Mode == UpstreamMode.SmtpOAuth2;
        var (tenant, client, secret) = smtp
            ? (cfg.Upstream.SmtpOAuth2.TenantId, cfg.Upstream.SmtpOAuth2.ClientId, cfg.Upstream.SmtpOAuth2.ClientSecret)
            : (cfg.Upstream.Graph.TenantId, cfg.Upstream.Graph.ClientId, cfg.Upstream.Graph.ClientSecret);
        var scope = smtp ? TokenProvider.SmtpScope : TokenProvider.GraphScope;

        con.Info($"MSAL: requesting token. Tenant={tenant} ClientId={client} Scope={scope}");
        var provider = new TokenProvider(tenant, client, secret, scope);
        try
        {
            var r = await provider.GetResultAsync(CancellationToken.None);
            con.Ok($"MSAL: token acquired (source: {r.AuthenticationResultMetadata.TokenSource}, expires {r.ExpiresOn:u})");
            var claims = JwtInfo.Decode(r.AccessToken);
            if (claims is null) { con.Warn("Token claims could not be decoded."); return provider; }

            con.Detail($"aud   = {claims.Audience}");
            con.Detail($"roles = {(claims.Roles.Count == 0 ? "(none)" : string.Join(", ", claims.Roles))}");
            con.Detail($"exp   = {claims.Expires:u}");
            con.Detail($"tid   = {claims.TenantId}   appid = {claims.AppId}");
            var needed = smtp ? "SMTP.SendAsApp" : "Mail.Send";
            if (!claims.Roles.Contains(needed, StringComparer.OrdinalIgnoreCase))
                con.Warn($"The token has no '{needed}' application role: sending will probably be refused. " +
                         "Add the permission in Entra ID and grant admin consent.");
            return provider;
        }
        catch (MsalServiceException ex)
        {
            con.Error($"MSAL: token request FAILED. Error code: {ex.ErrorCode}, HTTP status: {ex.StatusCode}");
            con.Error($"MSAL: {ex.Message}");
            if (ex.Claims is { Length: > 0 }) con.Error($"MSAL claims challenge: {ex.Claims}");
            return null;
        }
        catch (Exception ex)
        {
            con.Error($"MSAL: token request failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void OnCreated(TestConsole con, MailKit.Net.Smtp.SmtpClient client)
    {
        // Wrap whatever the sender set (e.g. skip-validation) so we can show the certificate details.
        var existing = client.ServerCertificateValidationCallback;
        client.ServerCertificateValidationCallback = (s, cert, chain, errors) =>
        {
            LogCertificate(con, cert, chain, errors);
            return existing is not null ? existing(s, cert, chain, errors) : errors == SslPolicyErrors.None;
        };
    }

    private static void OnConnected(TestConsole con, MailKit.Net.Smtp.SmtpClient client)
    {
        con.Ok($"Connected. Encrypted={client.IsEncrypted}" +
               (client.IsEncrypted ? $", TLS protocol {client.SslProtocol}, cipher suite {client.SslCipherSuite}" : ", no TLS"));
    }

    private static void LogCertificate(TestConsole con, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        con.Info("TLS: server certificate received");
        if (cert is not null)
        {
            using var c2 = new X509Certificate2(cert);
            con.Detail($"Subject: {c2.Subject}");
            con.Detail($"Issuer:  {c2.Issuer}");
            var san = c2.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
            var names = san is null ? "(none)" : string.Join(", ", san.EnumerateDnsNames().Concat(san.EnumerateIPAddresses().Select(i => i.ToString())));
            con.Detail($"SAN:     {names}");
            con.Detail($"Valid:   {c2.NotBefore:u} to {c2.NotAfter:u}");
        }
        if (errors == SslPolicyErrors.None) con.Ok("TLS: chain validation OK");
        else con.Error($"TLS: chain validation problems: {errors}");
        if (chain is not null)
            foreach (var st in chain.ChainStatus) con.Error($"TLS: chain status {st.Status}: {st.StatusInformation.Trim()}");
    }

    /// <summary>Logs each Graph HTTP call: method, URL, status, request-id headers and error body.</summary>
    private sealed class LoggingHandler(TestConsole con, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            con.Info($"HTTP {request.Method} {request.RequestUri}");
            var sw = Stopwatch.StartNew();
            var response = await base.SendAsync(request, ct);
            con.Info($"HTTP status {(int)response.StatusCode} {response.ReasonPhrase} in {sw.ElapsedMilliseconds} ms");
            foreach (var h in new[] { "request-id", "client-request-id", "x-ms-ags-diagnostic", "Date" })
                if (response.Headers.TryGetValues(h, out var v)) con.Detail($"{h}: {string.Join(",", v)}");
            if (!response.IsSuccessStatusCode && response.Content is not null)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                con.Error($"HTTP error body: {body}");
            }
            return response;
        }
    }
}
