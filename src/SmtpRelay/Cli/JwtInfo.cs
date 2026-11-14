using System.Text.Json;

namespace SmtpRelay.Cli;

public sealed record JwtClaims(string? Audience, IReadOnlyList<string> Roles, DateTimeOffset? Expires,
    string? Issuer, string? TenantId, string? AppId);

/// <summary>Decodes (does not validate) an access token's claims, to help diagnose permission problems.</summary>
public static class JwtInfo
{
    public static JwtClaims? Decode(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            var r = doc.RootElement;

            string? Str(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var roles = r.TryGetProperty("roles", out var rv) && rv.ValueKind == JsonValueKind.Array
                ? rv.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                : [];
            DateTimeOffset? exp = r.TryGetProperty("exp", out var ev) && ev.TryGetInt64(out var secs)
                ? DateTimeOffset.FromUnixTimeSeconds(secs) : null;
            return new JwtClaims(Str("aud"), roles, exp, Str("iss"), Str("tid"), Str("appid") ?? Str("azp"));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }
}
