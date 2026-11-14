using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmtpRelay.Config;

namespace SmtpRelay.Upstream;

/// <summary>Mode "SmtpOAuth2": Microsoft 365 smtp.office365.com with an app token (SASL XOAUTH2).</summary>
public sealed class SmtpOAuth2Sender(SmtpOAuth2UpstreamConfig cfg, ITokenProvider tokens, TimeSpan timeout,
    ILogger logger, IProtocolLogger? protocolLogger = null, SmtpHooks? hooks = null) : UpstreamSenderBase(timeout)
{
    protected override async Task<string> SendCoreAsync(MimeMessage message, string envelopeSender,
        IReadOnlyList<string> recipients, CancellationToken ct)
    {
        var token = await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);

        using var client = protocolLogger is null ? new SmtpClient() : new SmtpClient(protocolLogger);
        client.Timeout = (int)Math.Max(1000, Math.Min(int.MaxValue, Timeout.TotalMilliseconds));

        hooks?.Created?.Invoke(client);
        logger.LogDebug("Connecting to {Host}:{Port} (StartTls)", cfg.Host, cfg.Port);
        await client.ConnectAsync(cfg.Host, cfg.Port, SecureSocketOptions.StartTls, ct).ConfigureAwait(false);
        hooks?.Connected?.Invoke(client);
        await client.AuthenticateAsync(new SaslMechanismOAuth2(cfg.Mailbox, token), ct).ConfigureAwait(false);

        var response = await SendViaAsync(client, message, envelopeSender, recipients, ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
        return response;
    }
}
