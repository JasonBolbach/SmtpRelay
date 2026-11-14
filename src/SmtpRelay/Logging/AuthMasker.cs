namespace SmtpRelay.Logging;

/// <summary>
/// Masks AUTH payloads in an SMTP conversation, one line at a time, in the order the lines occur.
/// Covers "AUTH PLAIN &lt;b64&gt;", "AUTH XOAUTH2 &lt;b64&gt;", and the multi-step LOGIN/PLAIN exchange
/// where the client sends bare base64 lines after a "334" challenge.
/// One instance per connection (it is stateful).
/// </summary>
public sealed class AuthMasker(bool logCredentials)
{
    public const string Mask = "***";

    private bool _expectCredentialLine;

    /// <param name="line">The line without its CRLF.</param>
    /// <param name="fromClient">True for client-to-server lines.</param>
    public string Process(string line, bool fromClient)
    {
        if (logCredentials) return line;

        if (!fromClient)
        {
            // 334 = server is asking for (more) credential data.
            _expectCredentialLine = line.StartsWith("334", StringComparison.Ordinal);
            return line;
        }

        if (_expectCredentialLine)
        {
            _expectCredentialLine = false;
            return line == "*" ? line : Mask; // "*" cancels the exchange
        }

        if (line.StartsWith("AUTH ", StringComparison.OrdinalIgnoreCase))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3) return $"{parts[0]} {parts[1]} {Mask}";
        }
        return line;
    }
}
