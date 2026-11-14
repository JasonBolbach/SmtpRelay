using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Identity.Client;

namespace SmtpRelay.Upstream;

/// <summary>Maps upstream exceptions to the SMTP reply the client gets (spec section 5).</summary>
public static class UpstreamErrors
{
    public const int MaxTextLength = 400;

    public static UpstreamException Map(Exception ex)
    {
        switch (ex)
        {
            case UpstreamException ue:
                return ue;

            // Upstream answered with a 4xx/5xx: pass its code and text through.
            case SmtpCommandException sce:
            {
                var code = (int)sce.StatusCode;
                if (code < 400 || code > 599) code = 554;
                return new UpstreamException(code, Sanitize(sce.Message), ex);
            }

            // Wrong password / rejected token.
            case MailKit.Security.AuthenticationException:
                return new UpstreamException(535, Sanitize("Upstream authentication failed: " + ex.Message), ex);

            case MsalServiceException msal:
            {
                var transient = msal.StatusCode >= 500 || msal.StatusCode == 429;
                var text = $"Upstream OAuth token request failed ({msal.ErrorCode}): {msal.Message}";
                return new UpstreamException(transient ? 451 : 535, Sanitize(text), ex);
            }

            // TLS, protocol, connection, timeout and everything else: temporary.
            case SslHandshakeException:
                return new UpstreamException(451, Sanitize("Upstream TLS failure: " + ex.Message), ex);
            case TimeoutException:
                return new UpstreamException(451, "Upstream timed out.", ex);
            default:
                return new UpstreamException(451, Sanitize($"Upstream unavailable: {ex.GetType().Name}: {ex.Message}"), ex);
        }
    }

    /// <summary>Single line, no control characters, bounded length.</summary>
    public static string Sanitize(string text)
    {
        var chars = text.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var s = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return s.Length > MaxTextLength ? s[..MaxTextLength] : s;
    }
}
