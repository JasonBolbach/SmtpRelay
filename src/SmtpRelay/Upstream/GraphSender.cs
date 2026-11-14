using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MimeKit;
using SmtpRelay.Config;

namespace SmtpRelay.Upstream;

/// <summary>
/// Mode "Graph": POST /users/{mailbox}/sendMail with the raw MIME, base64 encoded, as text/plain.
/// Note: with MIME bodies Graph decides about the Sent Items copy itself, so
/// <c>SaveToSentItems</c> cannot be applied here.
/// </summary>
public sealed class GraphSender(GraphUpstreamConfig cfg, ITokenProvider tokens, HttpClient http, TimeSpan timeout, ILogger logger)
    : UpstreamSenderBase(timeout)
{
    /// <summary>Graph's request limit for a MIME sendMail call (the base64 body).</summary>
    public const int MaxBase64Bytes = 4 * 1024 * 1024;

    public static string BuildUrl(string mailbox) =>
        $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(mailbox)}/sendMail";

    protected override async Task<string> SendCoreAsync(MimeMessage message, string envelopeSender,
        IReadOnlyList<string> recipients, CancellationToken ct)
    {
        AddEnvelopeOnlyRecipientsAsBcc(message, recipients);

        using var ms = new MemoryStream();
        await message.WriteToAsync(ms, ct).ConfigureAwait(false);
        var base64 = Convert.ToBase64String(ms.ToArray());

        if (base64.Length > MaxBase64Bytes)
        {
            logger.LogError("Message is {Size:N0} bytes as base64; Graph sendMail allows about {Limit:N0}. Rejecting with 552. " +
                            "Use Mode SmtpOAuth2 for larger messages (about 35 MB).", base64.Length, MaxBase64Bytes);
            throw new UpstreamException(552, "Message too large for the Graph upstream (limit about 4 MB).");
        }

        var token = await tokens.GetAccessTokenAsync(ct).ConfigureAwait(false);
        var url = BuildUrl(cfg.Mailbox);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(base64, System.Text.Encoding.ASCII, "text/plain"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        logger.LogDebug("POST {Url} ({Size:N0} bytes base64)", url, base64.Length);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var requestId = Header(response, "request-id");
        var clientRequestId = Header(response, "client-request-id");
        logger.LogDebug("Graph response {Status} request-id={RequestId} client-request-id={ClientRequestId}",
            (int)response.StatusCode, requestId, clientRequestId);

        if (response.IsSuccessStatusCode)
            return $"Accepted by Graph ({(int)response.StatusCode}) request-id={requestId}";

        var detail = ExtractError(body);
        logger.LogError("Graph sendMail failed: {Status} {Detail} request-id={RequestId} body={Body}",
            (int)response.StatusCode, detail, requestId, body);
        throw new UpstreamException(MapStatus(response.StatusCode), UpstreamErrors.Sanitize($"Graph {(int)response.StatusCode}: {detail}"));
    }

    /// <summary>
    /// Graph reads recipients from the MIME headers, not the envelope. Anything in the envelope that is not
    /// already in To/Cc/Bcc is added as Bcc so blind copies still arrive.
    /// </summary>
    public static void AddEnvelopeOnlyRecipientsAsBcc(MimeMessage message, IReadOnlyList<string> recipients)
    {
        var known = message.To.Mailboxes.Concat(message.Cc.Mailboxes).Concat(message.Bcc.Mailboxes)
            .Select(m => m.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in recipients.Where(r => known.Add(MailboxAddress.Parse(r).Address)))
            message.Bcc.Add(MailboxAddress.Parse(r));
    }

    public static int MapStatus(HttpStatusCode status) => (int)status switch
    {
        413 => 552,
        429 => 451,
        >= 500 => 451,
        401 or 403 => 535,
        _ => 554,
    };

    public static string ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var code = e.TryGetProperty("code", out var c) ? c.GetString() : null;
                var msg = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                return $"{code}: {msg}".Trim(' ', ':');
            }
        }
        catch (JsonException) { }
        return string.IsNullOrWhiteSpace(body) ? "(no error body)" : body;
    }

    private static string Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) ? string.Join(",", v) : "-";
}
