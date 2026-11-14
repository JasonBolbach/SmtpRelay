using System.Net;
using SmtpRelay.Logging;
using SmtpServer;
using SmtpServer.Net;

namespace SmtpRelay.Listener;

/// <summary>Helpers to describe an SMTP session in log lines.</summary>
public static class SessionInfo
{
    public static IPEndPoint? Remote(ISessionContext context) =>
        context.Properties.TryGetValue(EndpointListener.RemoteEndPointKey, out var v) ? v as IPEndPoint : null;

    public static string ShortId(ISessionContext context) => context.SessionId.ToString("N")[..8];

    public static int ListenerPort(ISessionContext context) =>
        (context.EndpointDefinition.Endpoint as IPEndPoint)?.Port ?? 0;

    public static SessionScope Scope(ISessionContext context) =>
        new(ShortId(context), Remote(context)?.ToString() ?? "-", ListenerPort(context).ToString());

    /// <summary>Logs one line tagged with the session (id, client ip:port, listener port).</summary>
    public static void Log(this ILogger logger, ISessionContext context, LogLevel level, string message, Exception? ex = null)
    {
        using (logger.BeginScope(Scope(context)))
            logger.Log(level, ex, "{Message}", message);
    }
}
