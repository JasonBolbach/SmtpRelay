using System.Buffers;
using System.Diagnostics;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Listener;
using SmtpRelay.Upstream;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace SmtpRelay.Forwarding;

/// <summary>
/// Spec section 5: at the end of DATA, rewrite and forward upstream immediately. No queue, nothing stored.
/// The client gets 250 only if the upstream accepted the message.
/// </summary>
public sealed class ForwardingMessageStore(ConfigHolder config, Func<IUpstreamSender> senderFactory, ILogger logger) : MessageStore
{
    public override async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction,
        ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
    {
        var cfg = config.Current;
        var sw = Stopwatch.StartNew();
        try
        {
            var raw = buffer.ToArray();
            if (cfg.Rewrite.NormalizeLineEndings) raw = MessageRewriter.NormalizeLineEndings(raw);

            MimeMessage message;
            try
            {
                message = await MimeMessage.LoadAsync(new MemoryStream(raw), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Log(context, LogLevel.Error, "Message could not be parsed (554)", ex);
                return new SmtpResponse((SmtpReplyCode)554, "5.6.0 Message could not be parsed");
            }

            var envelopeSender = transaction.From.AsAddress();
            var recipients = transaction.To.Select(t => t.AsAddress()).ToList();

            logger.Log(context, LogLevel.Information,
                $"DATA received: {raw.Length:N0} bytes, Subject='{message.Subject}', recipients={recipients.Count}");
            if (cfg.Logging.LogMessageHeaders)
                logger.Log(context, LogLevel.Debug, "Headers (as received):" + Environment.NewLine +
                    string.Join(Environment.NewLine, message.Headers.Select(h => $"  {h.Field}: {h.Value}")));

            var rewrite = MessageRewriter.Rewrite(message, envelopeSender, cfg.Rewrite);
            logger.Log(context, LogLevel.Information,
                $"Rewrites applied: {(rewrite.Applied.Count == 0 ? "(none)" : string.Join(", ", rewrite.Applied))}; envelope sender <{rewrite.EnvelopeSender}>");
            if (cfg.Logging.LogMessageBodies)
                logger.Log(context, LogLevel.Debug, "Body: " + message.TextBody);

            try
            {
                var text = await senderFactory().SendAsync(message, rewrite.EnvelopeSender, recipients, cancellationToken).ConfigureAwait(false);
                logger.Log(context, LogLevel.Information, $"Upstream accepted in {sw.ElapsedMilliseconds} ms: {text}");
                return SmtpResponse.Ok;
            }
            catch (UpstreamException ue)
            {
                logger.Log(context, LogLevel.Error,
                    $"Upstream failed in {sw.ElapsedMilliseconds} ms: {ue.Code} {ue.Text}", ue.InnerException ?? ue);
                return new SmtpResponse((SmtpReplyCode)ue.Code, ue.Text);
            }
        }
        catch (OperationCanceledException)
        {
            logger.Log(context, LogLevel.Warning, "Session cancelled while forwarding.");
            return new SmtpResponse((SmtpReplyCode)451, "4.4.2 Relay shutting down, try again later");
        }
        catch (Exception ex)
        {
            logger.Log(context, LogLevel.Error, "Unexpected error while forwarding (451)", ex);
            return new SmtpResponse((SmtpReplyCode)451, "4.3.0 Internal relay error, try again later");
        }
    }
}
