using System.Net;

namespace SmtpRelay.Config;

public sealed record ValidationResult(List<string> Errors, List<string> Placeholders)
{
    public bool IsValid => Errors.Count == 0 && Placeholders.Count == 0;
}

public static class ConfigValidator
{
    private const string ZeroGuid = "00000000-0000-0000-0000-000000000000";

    public static ValidationResult Validate(RelayConfig c)
    {
        var errors = new List<string>();
        var placeholders = new List<string>();

        // Listeners
        var listeners = new (string Name, ListenerConfig L)[]
            { ("Plain", c.Listen.Plain), ("StartTls", c.Listen.StartTls), ("ImplicitTls", c.Listen.ImplicitTls) };
        foreach (var (name, l) in listeners)
            if (l.Enabled && (l.Port < 1 || l.Port > 65535))
                errors.Add($"Listen.{name}.Port {l.Port} is not a valid port.");
        var ports = listeners.Where(x => x.L.Enabled).Select(x => x.L.Port).ToList();
        if (ports.Count != ports.Distinct().Count()) errors.Add("Two enabled listeners use the same port.");
        if (ports.Count == 0) errors.Add("No listeners are enabled.");
        if (c.Listen.Addresses.Count == 0) errors.Add("Listen.Addresses is empty (use \"*\" for all).");
        foreach (var a in c.Listen.Addresses.Where(a => a != "*" && !IPAddress.TryParse(a, out _)))
            errors.Add($"Listen.Addresses entry '{a}' is not an IP address or '*'.");
        if (c.Listen.MaxMessageSizeMB < 1) errors.Add("Listen.MaxMessageSizeMB must be at least 1.");

        // Access control
        if (c.AllowedClients.Count == 0) errors.Add("AllowedClients is empty; every client would be rejected.");
        foreach (var a in c.AllowedClients.Where(a => !CidrMatcher.TryParse(a, out _)))
            errors.Add($"AllowedClients entry '{a}' is not an IP or CIDR range.");

        // Upstream
        var u = c.Upstream;
        if (u.TimeoutSeconds < 1) errors.Add("Upstream.TimeoutSeconds must be at least 1.");
        switch (u.Mode)
        {
            case UpstreamMode.Smtp:
                if (u.Smtp.Host.EndsWith("example.com", StringComparison.OrdinalIgnoreCase))
                    placeholders.Add("Upstream.Smtp.Host is still the placeholder (smtp.example.com).");
                if (u.Smtp.Password == "CHANGE_ME" && u.Smtp.Username.Length > 0)
                    placeholders.Add("Upstream.Smtp.Password is still CHANGE_ME.");
                if (u.Smtp.Port < 1 || u.Smtp.Port > 65535) errors.Add("Upstream.Smtp.Port is not a valid port.");
                break;
            case UpstreamMode.SmtpOAuth2:
                CheckOAuth("SmtpOAuth2", u.SmtpOAuth2.TenantId, u.SmtpOAuth2.ClientId, u.SmtpOAuth2.ClientSecret,
                    u.SmtpOAuth2.SecretExpires, u.SmtpOAuth2.Mailbox, errors, placeholders);
                break;
            case UpstreamMode.Graph:
                CheckOAuth("Graph", u.Graph.TenantId, u.Graph.ClientId, u.Graph.ClientSecret,
                    u.Graph.SecretExpires, u.Graph.Mailbox, errors, placeholders);
                break;
        }

        // Rewrite / test address
        if (!IsEmail(c.Rewrite.FromAddress)) errors.Add("Rewrite.FromAddress is not a valid email address.");
        else if (c.Rewrite.FromAddress.EndsWith("@example.com", StringComparison.OrdinalIgnoreCase))
            placeholders.Add("Rewrite.FromAddress is still the placeholder (relay@example.com).");
        if (!IsEmail(c.TestAddress)) errors.Add("TestAddress is not a valid email address.");

        if (c.Logging.RetentionDays < 1) errors.Add("Logging.RetentionDays must be at least 1.");
        return new ValidationResult(errors, placeholders);
    }

    private static void CheckOAuth(string section, string tenant, string client, string secret, string expires,
        string mailbox, List<string> errors, List<string> placeholders)
    {
        if (tenant == ZeroGuid) placeholders.Add($"Upstream.{section}.TenantId is still the placeholder.");
        if (client == ZeroGuid) placeholders.Add($"Upstream.{section}.ClientId is still the placeholder.");
        if (secret == "CHANGE_ME") placeholders.Add($"Upstream.{section}.ClientSecret is still CHANGE_ME.");
        if (mailbox.EndsWith("@example.com", StringComparison.OrdinalIgnoreCase))
            placeholders.Add($"Upstream.{section}.Mailbox is still the placeholder.");
        if (!DateTime.TryParse(expires, out _)) errors.Add($"Upstream.{section}.SecretExpires is not a valid date.");
    }

    private static bool IsEmail(string s)
    {
        var at = s.IndexOf('@');
        return at > 0 && at < s.Length - 1 && !s.Contains(' ');
    }
}
