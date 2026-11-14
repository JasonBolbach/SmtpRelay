using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmtpRelay.Config;

namespace SmtpRelay.Upstream;

/// <summary>Mode "Smtp": user/password (or no auth if Username is empty).</summary>
public sealed class SmtpSender(SmtpUpstreamConfig cfg, TimeSpan timeout, ILogger logger, IProtocolLogger? protocolLogger = null, SmtpHooks? hooks = null, Func<bool>? logCredentials = null)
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

    /// <summary>The name the server advertises in its AUTH line.</summary>
    public static string MechanismName(UpstreamAuth a) => a switch
    {
        UpstreamAuth.Plain => "PLAIN",
        UpstreamAuth.Login => "LOGIN",
        UpstreamAuth.CramMd5 => "CRAM-MD5",
        UpstreamAuth.DigestMd5 => "DIGEST-MD5",
        UpstreamAuth.Ntlm => "NTLM", // "Secure Password Authentication" (SPA)
        UpstreamAuth.ScramSha1 => "SCRAM-SHA-1",
        UpstreamAuth.ScramSha256 => "SCRAM-SHA-256",
        _ => throw new ArgumentOutOfRangeException(nameof(a), a, "Auto has no fixed mechanism."),
    };

    /// <summary>Builds the SASL mechanism for an explicit choice. For NTLM the username may be DOMAIN\user.</summary>
    public static SaslMechanism CreateMechanism(SmtpUpstreamConfig c)
    {
        var user = c.Username;
        var pass = c.Password;
        return c.AuthMechanism switch
        {
            UpstreamAuth.Plain => new SaslMechanismPlain(user, pass),
            UpstreamAuth.Login => new SaslMechanismLogin(user, pass),
            UpstreamAuth.CramMd5 => new SaslMechanismCramMd5(user, pass),
            UpstreamAuth.DigestMd5 => new SaslMechanismDigestMd5(user, pass),
            UpstreamAuth.ScramSha1 => new SaslMechanismScramSha1(user, pass),
            UpstreamAuth.ScramSha256 => new SaslMechanismScramSha256(user, pass),
            UpstreamAuth.Ntlm => user.Contains('\\')
                ? new SaslMechanismNtlm(new System.Net.NetworkCredential(user[(user.IndexOf('\\') + 1)..], pass, user[..user.IndexOf('\\')]))
                : new SaslMechanismNtlm(user, pass),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.AuthMechanism, "Auto has no fixed mechanism."),
        };
    }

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
            var offered = string.Join(", ", client.AuthenticationMechanisms);
            logger.LogDebug("Upstream offers AUTH: {Offered}", offered.Length == 0 ? "(none)" : offered);
            // Brackets make leading/trailing spaces in the configured password visible. Nothing is trimmed.
            var shown = logCredentials?.Invoke() == true ? $" with password [{cfg.Password}]" : "";
            logger.LogDebug("Authenticating as {User}{Password} using {Mechanism}", cfg.Username, shown, cfg.AuthMechanism);

            if (cfg.AuthMechanism == UpstreamAuth.Auto)
            {
                await client.AuthenticateAsync(cfg.Username, cfg.Password, ct).ConfigureAwait(false);
            }
            else
            {
                var name = MechanismName(cfg.AuthMechanism);
                if (!client.AuthenticationMechanisms.Contains(name))
                    throw new UpstreamException(535, UpstreamErrors.Sanitize(
                        $"Upstream does not offer {name} authentication (it offers: {(offered.Length == 0 ? "nothing, or TLS is required first" : offered)}). " +
                        "Change Upstream.Smtp.AuthMechanism, or check Security."));
                await client.AuthenticateAsync(CreateMechanism(cfg), ct).ConfigureAwait(false);
            }
        }

        var response = await SendViaAsync(client, message, envelopeSender, recipients, ct).ConfigureAwait(false);
        await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
        return response;
    }
}
