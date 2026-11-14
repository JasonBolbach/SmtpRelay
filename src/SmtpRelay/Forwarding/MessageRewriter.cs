using MimeKit;
using SmtpRelay.Config;

namespace SmtpRelay.Forwarding;

public sealed record RewriteResult(string EnvelopeSender, List<string> Applied);

/// <summary>The "anti-550" changes from spec section 5.1.</summary>
public static class MessageRewriter
{
    /// <summary>Converts bare LF (and bare CR) to CRLF. Existing CRLF pairs are left alone.</summary>
    public static byte[] NormalizeLineEndings(byte[] data)
    {
        var output = new List<byte>(data.Length + 64);
        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (b == '\r')
            {
                output.Add((byte)'\r');
                output.Add((byte)'\n');
                if (i + 1 < data.Length && data[i + 1] == '\n') i++;
            }
            else if (b == '\n')
            {
                output.Add((byte)'\r');
                output.Add((byte)'\n');
            }
            else output.Add(b);
        }
        return output.ToArray();
    }

    /// <summary>Modifies <paramref name="message"/> in place and returns the envelope sender to use.</summary>
    public static RewriteResult Rewrite(MimeMessage message, string originalEnvelopeSender, RewriteConfig cfg)
    {
        var applied = new List<string>();
        var fromAddress = cfg.FromAddress;
        var original = message.From.Mailboxes.FirstOrDefault();

        if (cfg.RewriteFromHeader)
        {
            var name = !string.IsNullOrEmpty(cfg.FromDisplayName) ? cfg.FromDisplayName
                : cfg.KeepOriginalDisplayName ? original?.Name : null;
            var newFrom = new MailboxAddress(string.IsNullOrEmpty(name) ? null : name, fromAddress);

            if (cfg.OriginalFromToReplyTo && original is not null &&
                !string.Equals(original.Address, fromAddress, StringComparison.OrdinalIgnoreCase) &&
                !(cfg.PreserveExistingReplyTo && message.ReplyTo.Count > 0))
            {
                message.ReplyTo.Clear();
                message.ReplyTo.Add(original);
                applied.Add("OriginalFromToReplyTo");
            }

            message.From.Clear();
            message.From.Add(newFrom);
            applied.Add("RewriteFromHeader");

            if (cfg.RemoveSenderHeader && message.Sender is not null &&
                !string.Equals(message.Sender.Address, fromAddress, StringComparison.OrdinalIgnoreCase))
            {
                message.Sender = null;
                applied.Add("RemoveSenderHeader");
            }
        }

        if (cfg.AddMissingDate && !message.Headers.Contains(HeaderId.Date))
        {
            message.Date = DateTimeOffset.Now;
            applied.Add("AddMissingDate");
        }

        if (cfg.AddMissingMessageId && string.IsNullOrWhiteSpace(message.MessageId))
        {
            var at = fromAddress.LastIndexOf('@');
            var domain = at >= 0 && at < fromAddress.Length - 1 ? fromAddress[(at + 1)..] : "localhost";
            message.MessageId = $"{Guid.NewGuid():N}@{domain}";
            applied.Add("AddMissingMessageId");
        }

        var envelope = originalEnvelopeSender;
        if (cfg.RewriteEnvelopeSender)
        {
            envelope = fromAddress;
            applied.Add("RewriteEnvelopeSender");
        }
        return new RewriteResult(envelope, applied);
    }
}
