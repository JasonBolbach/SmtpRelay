using SmtpRelay.Config;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace SmtpRelay.Listener;

/// <summary>Enforces AllowedClients (at MAIL FROM) and AllowedRecipients (at RCPT TO).</summary>
public sealed class RelayMailboxFilter(ConfigHolder config, ILogger logger) : IMailboxFilter
{
    public Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox from, int size, CancellationToken cancellationToken)
    {
        var remote = SessionInfo.Remote(context);
        if (remote is null || !AccessRules.IsClientAllowed(config.Current.AllowedClients, remote.Address))
        {
            logger.Log(context, LogLevel.Warning, $"REJECTED: client {remote?.Address} is not in AllowedClients (554)");
            throw new SmtpResponseException(new SmtpResponse((SmtpReplyCode)554, "5.7.1 Client address not allowed to relay"), true);
        }

        logger.Log(context, LogLevel.Information, $"MAIL FROM:<{from.AsAddress()}> size={size}");
        return Task.FromResult(true);
    }

    public Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
    {
        var address = to.AsAddress();
        if (!AccessRules.IsRecipientAllowed(config.Current.AllowedRecipients, address))
        {
            logger.Log(context, LogLevel.Warning, $"REJECTED recipient <{address}>: not in AllowedRecipients (550)");
            return Task.FromResult(false);
        }

        logger.Log(context, LogLevel.Information, $"RCPT TO:<{address}>");
        return Task.FromResult(true);
    }
}
