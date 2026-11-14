using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmtpRelay.Config;

namespace SmtpRelay.Upstream;

/// <summary>Mode "Smtp": user/password (or no auth if Username is empty).</summary>
public sealed class SmtpSender(SmtpUpstreamConfig cfg, TimeSpan timeout, ILogger logger, IProtocolLogger? protocolLogger = null, SmtpHooks? hooks = null)
    : UpstreamSenderBase(timeout)
{
    public static SecureSocketOptions MapSecurity(UpstreamSecurity s) => s switch
    {
        UpstreamSecurity.None => SecureSocketOptions.None,
        UpstreamSecurity.StartTls => SecureSocketOptions.StartTls,
        UpstreamSecurity.StartTlsWhenAvailable => SecureSocketOptions.StartTlsWhenAvailable,
        UpstreamSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        _ => SecureSocketOptions.Auto,
    };

    protected override async Task<string> SendCoreAsync(MimeMessage message, string envelopeSender,
        IReadOnlyList<string> recipients, CancellationToken ct)
    {
        using var client = protocolLogger is null ? new SmtpClient() : new SmtpClient(protocolLogger);
        client.Timeout = (int)Math.Max(1000, Math.Min(int.MaxValue, Timeout.TotalMilliseconds));
        if (cfg.SkipCertificateValidation)
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;

        hooks?.Created?.Invoke(client);
        logger.LogDebug("Connecting to {Host}:{Port} ({Security})", cfg.Host, cfg.Port, cfg.Security);
        await client.ConnectAsync(cfg.Host, cfg.Port, MapSecurity(cfg.Security), ct).ConfigureAwait(false);

        hooks?.Connected?.Invoke(client);

        if (!string.IsNullOrEmpty(cfg.Username))
        {
            logger.LogDebug("Authenticating as {User}", cfg.Username);
            await client.AuthenticateAsync(cfg.Username, cfg.Password, ct).ConfigureAwait(false);
        }

        var response = await SendViaAsync(client, message, envelopeSender, recipients, ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
        return response;
    }
}
