using System.Globalization;
using SmtpRelay.Config;

namespace SmtpRelay.Upstream;

public enum SecretExpiryState { NotApplicable, Ok, ExpiringSoon, Expired }

public sealed record SecretExpiryStatus(SecretExpiryState State, int DaysLeft, string Message);

/// <summary>Spec 6: warn daily in the last 30 days, and at every startup once expired.</summary>
public static class SecretExpiry
{
    public const int WarnDays = 30;

    public static SecretExpiryStatus Check(UpstreamConfig cfg, DateOnly today)
    {
        var expires = cfg.Mode switch
        {
            UpstreamMode.SmtpOAuth2 => cfg.SmtpOAuth2.SecretExpires,
            UpstreamMode.Graph => cfg.Graph.SecretExpires,
            _ => null,
        };
        if (expires is null) return new(SecretExpiryState.NotApplicable, 0, "No client secret in use.");
        if (!DateOnly.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return new(SecretExpiryState.NotApplicable, 0, $"SecretExpires '{expires}' is not a valid date.");

        var left = date.DayNumber - today.DayNumber;
        if (left < 0) return new(SecretExpiryState.Expired, left, $"The client secret EXPIRED on {date:yyyy-MM-dd}. Create a new one in Entra ID.");
        if (left <= WarnDays) return new(SecretExpiryState.ExpiringSoon, left, $"The client secret expires in {left} day(s) on {date:yyyy-MM-dd}.");
        return new(SecretExpiryState.Ok, left, $"The client secret expires on {date:yyyy-MM-dd} ({left} days).");
    }
}
