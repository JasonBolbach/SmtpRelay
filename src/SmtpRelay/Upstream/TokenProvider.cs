using Microsoft.Identity.Client;

namespace SmtpRelay.Upstream;

public interface ITokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken ct);
}

/// <summary>
/// MSAL client-credentials tokens. MSAL caches in memory and renews shortly before expiry,
/// so calling this per message is cheap.
/// </summary>
public sealed class TokenProvider : ITokenProvider
{
    public const string SmtpScope = "https://outlook.office365.com/.default";
    public const string GraphScope = "https://graph.microsoft.com/.default";

    private readonly IConfidentialClientApplication _app;
    private readonly string[] _scopes;

    public TokenProvider(string tenantId, string clientId, string clientSecret, string scope)
    {
        _scopes = [scope];
        _app = ConfidentialClientApplicationBuilder.Create(clientId)
            .WithClientSecret(clientSecret)
            .WithAuthority($"https://login.microsoftonline.com/{tenantId}")
            .Build();
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        var result = await GetResultAsync(ct).ConfigureAwait(false);
        return result.AccessToken;
    }

    /// <summary>Full result (expiry, token source) for diagnostics such as --test-upstream.</summary>
    public Task<AuthenticationResult> GetResultAsync(CancellationToken ct) =>
        _app.AcquireTokenForClient(_scopes).ExecuteAsync(ct);
}
