using System.Net;
using System.Security.Authentication;
using SmtpRelay.Certificates;
using SmtpRelay.Config;
using SmtpRelay.Forwarding;
using SmtpRelay.Upstream;
using SmtpServer;
using SmtpServer.ComponentModel;

namespace SmtpRelay.Listener;

/// <summary>
/// Runs one SmtpServer per enabled port and address, so one port failing to bind
/// (for example 25 already in use) does not stop the others.
/// </summary>
public sealed class SmtpListenerHost(ConfigHolder config, Func<IUpstreamSender> senderFactory, ILoggerFactory loggerFactory)
    : IAsyncDisposable
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("Listener");
    private readonly ConfigCertificateFactory _certs = new(config);
    private CancellationTokenSource? _cts;
    private readonly List<(string Name, SmtpServer.SmtpServer Server, Task Run)> _servers = [];

    /// <summary>Endpoints actually listening (name, address:port), for startup logging and tests.</summary>
    public IReadOnlyList<string> Bound => _servers.Select(s => s.Name).ToList();

    public static IEnumerable<IPAddress> ResolveAddresses(IEnumerable<string> addresses)
    {
        foreach (var a in addresses)
        {
            if (a == "*") { yield return IPAddress.Any; yield return IPAddress.IPv6Any; }
            else if (IPAddress.TryParse(a, out var ip)) yield return ip;
        }
    }

    public void Start()
    {
        Stop();
        var cfg = config.Current;
        _cts = new CancellationTokenSource();

        var listeners = new[]
        {
            (Name: "Plain", L: cfg.Listen.Plain, Tls: false, Implicit: false),
            (Name: "StartTls", L: cfg.Listen.StartTls, Tls: true, Implicit: false),
            (Name: "ImplicitTls", L: cfg.Listen.ImplicitTls, Tls: true, Implicit: true),
        };

        var hasCert = ConfigCertificateFactory.HasCertificate(cfg.Certificate);
        foreach (var l in listeners.Where(x => x.L.Enabled))
        {
            if (l.Tls && !hasCert)
            {
                _logger.LogError("Listener {Name} (port {Port}) NOT started: relay.json has no certificate. Run --regen-cert.", l.Name, l.L.Port);
                continue;
            }
            foreach (var ip in ResolveAddresses(cfg.Listen.Addresses))
                StartOne(cfg, l.Name, l.L.Port, ip, l.Tls, l.Implicit);
        }
    }

    private void StartOne(RelayConfig cfg, string name, int port, IPAddress ip, bool tls, bool isImplicit)
    {
        var label = $"{name} {ip}:{port}";
        var sessionLogger = loggerFactory.CreateLogger("Session");

        var options = new SmtpServerOptionsBuilder()
            .ServerName(cfg.Listen.ServerName)
            .MaxMessageSize(cfg.Listen.MaxMessageSizeMB * 1024 * 1024, MaxMessageSizeHandling.Strict)
            .Endpoint(e =>
            {
                e.Endpoint(new IPEndPoint(ip, port))
                    .AuthenticationRequired(false)       // spec 3: unauthenticated clients are fine
                    .AllowUnsecureAuthentication(true)   // spec 3: AUTH offered without TLS
                    .SessionTimeout(TimeSpan.FromSeconds(cfg.Listen.ClientIdleTimeoutSeconds));
                if (tls)
                {
                    e.IsSecure(isImplicit)               // true = TLS on connect, false = STARTTLS offered
                        .Certificate(_certs)
                        .SupportedSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13);
                }
            })
            .Build();

        var services = new SmtpServer.ComponentModel.ServiceProvider();
        services.Add(new TappingEndpointListenerFactory(new SmtpServer.Net.EndpointListenerFactory(), config, loggerFactory.CreateLogger("Protocol")));
        services.Add(new AcceptAllAuthenticator(sessionLogger, () => config.Current.Logging.LogCredentials));
        services.Add(new RelayMailboxFilter(config, sessionLogger));
        services.Add(new ForwardingMessageStore(config, senderFactory, sessionLogger));

        var server = new SmtpServer.SmtpServer(options, services);
        server.SessionCreated += (_, e) =>
        {
            sessionLogger.Log(e.Context, LogLevel.Information, "Connected");
            e.Context.CommandExecuting += (_, c) =>
            {
                if (c.Command is SmtpServer.Protocol.AuthCommand auth)
                    sessionLogger.Log(c.Context, LogLevel.Information, $"AUTH mechanism {auth.Method}");
                if (!config.Current.Logging.LogProtocol)
                    sessionLogger.Log(c.Context, LogLevel.Debug, $"Client command: {c.Command.GetType().Name}");
            };
            e.Context.SessionAuthenticated += (_, _) =>
                sessionLogger.Log(e.Context, LogLevel.Information, $"Authenticated as '{e.Context.Authentication.User}'");
        };
        server.SessionCompleted += (_, e) => sessionLogger.Log(e.Context, LogLevel.Information, "Disconnected");
        server.SessionFaulted += (_, e) =>
        {
            // A client that just drops the connection (no QUIT) is routine for old devices.
            if (e.Exception is System.IO.IOException or System.Net.Sockets.SocketException)
                sessionLogger.Log(e.Context, LogLevel.Information, $"Client dropped the connection: {e.Exception.GetBaseException().Message}");
            else
                sessionLogger.Log(e.Context, LogLevel.Error, "Session faulted", e.Exception);
        };
        server.SessionCancelled += (_, e) => sessionLogger.Log(e.Context, LogLevel.Information, "Session cancelled");

        var run = Task.Run(async () =>
        {
            try { await server.StartAsync(_cts!.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "Listener {Label} failed (is the port already in use?)", label); }
        });
        _servers.Add((label, server, run));
        _logger.LogInformation("Listener started: {Label}{Mode}", label, tls ? (isImplicit ? " (implicit TLS)" : " (STARTTLS)") : " (plaintext)");
    }

    public void Stop()
    {
        if (_cts is null) return;
        _cts.Cancel();
        foreach (var (_, server, _) in _servers) server.Shutdown();
        try { Task.WaitAll(_servers.Select(s => s.Run).ToArray(), TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        _servers.Clear();
        _cts.Dispose();
        _cts = null;
        _logger.LogInformation("Listeners stopped.");
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}
