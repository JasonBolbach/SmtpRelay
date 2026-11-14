using MailKit.Net.Smtp;

namespace SmtpRelay.Upstream;

/// <summary>Optional callbacks used by --test-upstream to observe the real sender (no effect on the service).</summary>
public sealed record SmtpHooks(Action<SmtpClient>? Created = null, Action<SmtpClient>? Connected = null);
