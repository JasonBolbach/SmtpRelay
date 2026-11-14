using MimeKit;

namespace SmtpRelay.Upstream;

/// <summary>Applies the upstream timeout and translates every failure into an <see cref="UpstreamException"/>.</summary>
public abstract class UpstreamSenderBase(TimeSpan timeout) : IUpstreamSender
{
    protected TimeSpan Timeout { get; } = timeout;

    public async Task<string> SendAsync(MimeMessage message, string envelopeSender,
        IReadOnlyList<string> recipients, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Timeout);
        try
        {
            return await SendCoreAsync(message, envelopeSender, recipients, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpstreamException(451, $"Upstream timed out after {Timeout.TotalSeconds:0} s.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw UpstreamErrors.Map(ex);
        }
    }

    protected abstract Task<string> SendCoreAsync(MimeMessage message, string envelopeSender,
        IReadOnlyList<string> recipients, CancellationToken ct);

    /// <summary>Envelope sender; falls back to the From header if the client sent an empty MAIL FROM.</summary>
    protected static MailboxAddress ParseSender(MimeMessage message, string envelopeSender) =>
        !string.IsNullOrWhiteSpace(envelopeSender) ? MailboxAddress.Parse(envelopeSender)
        : message.From.Mailboxes.FirstOrDefault() ?? MailboxAddress.Parse("postmaster@localhost");

    /// <summary>Sends and fails if the upstream rejected any recipient, so mail is never silently dropped.</summary>
    protected static async Task<string> SendViaAsync(MailKit.IMailTransport client, MimeMessage message,
        string envelopeSender, IReadOnlyList<string> recipients, CancellationToken ct)
    {
        var result = await MailKit.IMailTransportExtensions.SendAsync(client, FormatOptions.Default, message,
            ParseSender(message, envelopeSender), ParseRecipients(recipients), ct).ConfigureAwait(false);
        if (result.RejectedRecipients.Count > 0)
            throw new UpstreamException(550, UpstreamErrors.Sanitize(
                "Upstream rejected recipient(s): " + string.Join(", ", result.RejectedRecipients)));
        return result.ResponseText ?? "OK";
    }

    protected static List<MailboxAddress> ParseRecipients(IReadOnlyList<string> recipients) =>
        recipients.Select(MailboxAddress.Parse).ToList();
}
