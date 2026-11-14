using MailKit;
using Microsoft.Extensions.Logging;
using SmtpRelay.Config;

namespace SmtpRelay.Upstream;

public static class UpstreamSenderFactory
{
    /// <param name="tokens">Overrides the token provider (used by --test-upstream to share one with its diagnostics).</param>
    public static IUpstreamSender Create(UpstreamConfig cfg, ILogger logger, IProtocolLogger? protocolLogger = null,
        HttpClient? http = null, ITokenProvider? tokens = null, SmtpHooks? hooks = null, Func<bool>? logCredentials = null)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, cfg.TimeoutSeconds));
        switch (cfg.Mode)
        {
            case UpstreamMode.Smtp:
                return new SmtpSender(cfg.Smtp, timeout, logger, protocolLogger, hooks, logCredentials);
            case UpstreamMode.SmtpOAuth2:
                var s = cfg.SmtpOAuth2;
                return new SmtpOAuth2Sender(s, tokens ?? new TokenProvider(s.TenantId, s.ClientId, s.ClientSecret, TokenProvider.SmtpScope),
                    timeout, logger, protocolLogger, hooks);
            case UpstreamMode.Graph:
                var g = cfg.Graph;
                return new GraphSender(g, tokens ?? new TokenProvider(g.TenantId, g.ClientId, g.ClientSecret, TokenProvider.GraphScope),
                    http ?? new HttpClient(), timeout, logger);
            default:
                throw new ArgumentOutOfRangeException(nameof(cfg), cfg.Mode, "Unknown upstream mode.");
        }
    }
}
