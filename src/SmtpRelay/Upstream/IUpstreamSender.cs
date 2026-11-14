using MimeKit;

namespace SmtpRelay.Upstream;

/// <summary>
/// An upstream failure already translated into the SMTP reply the relay should give its client.
/// Code is 4xx (temporary) or 5xx (permanent); Text is single-line and safe to put in a reply.
/// </summary>
public sealed class UpstreamException(int code, string text, Exception? inner = null)
    : Exception($"{code} {text}", inner)
{
    public int Code { get; } = code;
    public string Text { get; } = text;
}

public interface IUpstreamSender
{
    /// <summary>
    /// Delivers the message to the envelope <paramref name="recipients"/> (not the To/Cc headers).
    /// Returns the upstream's success text. Throws <see cref="UpstreamException"/> on any upstream failure.
    /// </summary>
    Task<string> SendAsync(MimeMessage message, string envelopeSender, IReadOnlyList<string> recipients,
        CancellationToken cancellationToken);
}
