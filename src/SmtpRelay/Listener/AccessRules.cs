using System.Net;
using SmtpRelay.Config;

namespace SmtpRelay.Listener;

public static class AccessRules
{
    /// <summary>True if the address matches any IP or CIDR entry in <paramref name="allowedClients"/>.</summary>
    public static bool IsClientAllowed(IEnumerable<string> allowedClients, IPAddress address) =>
        allowedClients.Any(rule => CidrMatcher.TryParse(rule, out var m) && m!.Contains(address));

    /// <summary>
    /// Entries are full addresses or "@domain" patterns (case-insensitive).
    /// An empty list allows any recipient.
    /// </summary>
    public static bool IsRecipientAllowed(IReadOnlyCollection<string> allowedRecipients, string address)
    {
        if (allowedRecipients.Count == 0) return true;
        var at = address.LastIndexOf('@');
        var domain = at >= 0 ? address[at..] : "";
        foreach (var rule in allowedRecipients)
        {
            var r = rule.Trim();
            if (r.StartsWith('@'))
            {
                if (string.Equals(r, domain, StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (string.Equals(r, address, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
