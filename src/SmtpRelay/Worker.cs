using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using SmtpRelay.Certificates;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;

namespace SmtpRelay;

public class Worker(ILogger<Worker> logger, ILoggerFactory loggerFactory, IHostApplicationLifetime lifetime) : BackgroundService
{
    private IUpstreamSender? _sender;
    private UpstreamConfig? _senderFor;
    private readonly object _senderLock = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var path = ConfigLoader.DefaultPath;
        RelayConfig config;
        try
        {
            config = ConfigLoader.Load(path);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Cannot load {Path}. Stopping.", path);
            Stop(2);
            return;
        }

        var result = ConfigValidator.Validate(config);
        foreach (var e in result.Errors) logger.LogError("Config error: {Problem}", e);
        foreach (var p in result.Placeholders) logger.LogError("Config placeholder: {Problem}", p);
        if (!result.IsValid)
        {
            logger.LogError("{Path} has errors or placeholder values; listeners are NOT started. Edit the file and restart.", path);
            Stop(2);
            return;
        }

        try
        {
            CertificateService.EnsureCertificate(path, config, logger);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not generate a certificate; TLS listeners will not start.");
        }

        var holder = new ConfigHolder(config);
        using var watcher = new ConfigWatcher(path, holder, logger);
        await using var listeners = new SmtpListenerHost(holder, () => GetSender(holder), loggerFactory);

        // Listener settings changed: restart them. Everything else is read live from the holder.
        holder.Changed += (old, next) =>
        {
            LogStartupSummary(path, next);
            if (ConfigHolder.ListenersDiffer(old, next))
            {
                logger.LogInformation("Listener settings changed; restarting listeners.");
                listeners.Start();
            }
        };

        logger.LogInformation("SmtpRelay {Version} starting", Assembly.GetExecutingAssembly().GetName().Version);
        LogStartupSummary(path, config);
        LogAddresses();
        NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            logger.LogInformation("Network address change detected.");
            LogAddresses();
        };

        listeners.Start();
        if (listeners.Bound.Count == 0)
            logger.LogError("No listeners are running. Check the messages above.");

        // Secret expiry: warn at startup, then daily.
        while (!stoppingToken.IsCancellationRequested)
        {
            var s = SecretExpiry.Check(holder.Current.Upstream, DateOnly.FromDateTime(DateTime.Now));
            if (s.State == SecretExpiryState.Expired) logger.LogError("{Message}", s.Message);
            else if (s.State == SecretExpiryState.ExpiringSoon) logger.LogWarning("{Message}", s.Message);
            if (ConfigCertificateFactory.HasCertificate(holder.Current.Certificate))
            {
                var cs = CertificateService.CheckExpiry(holder.Current.Certificate, DateOnly.FromDateTime(DateTime.Now));
                if (cs.State == CertExpiryState.Expired) logger.LogError("{Message}", cs.Message);
                else if (cs.State == CertExpiryState.ExpiringSoon) logger.LogWarning("{Message}", cs.Message);
            }
            try { await Task.Delay(TimeSpan.FromHours(24), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }

    private IUpstreamSender GetSender(ConfigHolder holder)
    {
        var cfg = holder.Current.Upstream;
        lock (_senderLock)
        {
            if (_sender is null || !ReferenceEquals(_senderFor, cfg))
            {
                _sender = UpstreamSenderFactory.Create(cfg, loggerFactory.CreateLogger("Upstream"),
                    logCredentials: () => holder.Current.Logging.LogCredentials);
                _senderFor = cfg;
            }
            return _sender;
        }
    }

    private void LogStartupSummary(string path, RelayConfig c)
    {
        logger.LogInformation("Config: {Path}", path);
        logger.LogInformation("Upstream mode: {Mode}", c.Upstream.Mode);
        logger.LogInformation("Listeners: plain={Plain}, starttls={StartTls}, implicit-tls={Implicit}; addresses={Addresses}",
            c.Listen.Plain.Enabled ? c.Listen.Plain.Port : "off",
            c.Listen.StartTls.Enabled ? c.Listen.StartTls.Port : "off",
            c.Listen.ImplicitTls.Enabled ? c.Listen.ImplicitTls.Port : "off",
            string.Join(",", c.Listen.Addresses));
        var cert = c.Certificate;
        logger.LogInformation("Certificate: {Cert}", string.IsNullOrEmpty(cert.Thumbprint)
            ? "none" : $"thumbprint {cert.Thumbprint}, expires {cert.Expires}");
        logger.LogInformation("{Message}", SecretExpiry.Check(c.Upstream, DateOnly.FromDateTime(DateTime.Now)).Message);
    }

    private void LogAddresses()
    {
        try
        {
            var ips = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address))
                .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal)
                .Select(a => a.ToString());
            logger.LogInformation("Machine {Name} IP addresses: {Ips}", Environment.MachineName, string.Join(", ", ips));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not list IP addresses.");
        }
    }

    private void Stop(int exitCode)
    {
        Environment.ExitCode = exitCode;
        lifetime.StopApplication();
    }
}
