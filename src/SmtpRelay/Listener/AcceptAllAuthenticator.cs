using SmtpServer;
using SmtpServer.Authentication;

namespace SmtpRelay.Listener;

/// <summary>Spec section 3 (decided): any username and password is accepted. Access is limited by AllowedClients.</summary>
public sealed class AcceptAllAuthenticator(ILogger logger, Func<bool> logCredentials) : IUserAuthenticator
{
    public Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
    {
        var detail = logCredentials() ? $" password='{password}'" : "";
        logger.Log(context, LogLevel.Information, $"AUTH accepted for user '{user}'{detail}");
        return Task.FromResult(true);
    }
}
