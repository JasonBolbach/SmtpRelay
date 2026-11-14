namespace SmtpRelay.Config;

public sealed class RelayConfig
{
    public ListenConfig Listen { get; set; } = new();
    public List<string> AllowedClients { get; set; } = ["127.0.0.1", "::1", "192.168.1.0/24"];
    public List<string> AllowedRecipients { get; set; } = [];
    public CertificateConfig Certificate { get; set; } = new();
    public UpstreamConfig Upstream { get; set; } = new();
    public RewriteConfig Rewrite { get; set; } = new();
    public string TestAddress { get; set; } = "you@example.com";
    public LoggingConfig Logging { get; set; } = new();
    public bool ReloadOnChange { get; set; } = true;
}

public sealed class ListenConfig
{
    public List<string> Addresses { get; set; } = ["*"];
    public ListenerConfig Plain { get; set; } = new() { Enabled = true, Port = 25 };
    public ListenerConfig StartTls { get; set; } = new() { Enabled = true, Port = 587 };
    public ListenerConfig ImplicitTls { get; set; } = new() { Enabled = true, Port = 465 };
    public string ServerName { get; set; } = "smtprelay.local";
    public int MaxMessageSizeMB { get; set; } = 35;
    public int ClientIdleTimeoutSeconds { get; set; } = 120;
}

public sealed class ListenerConfig
{
    public bool Enabled { get; set; }
    public int Port { get; set; }
}

public sealed class CertificateConfig
{
    public string PfxBase64 { get; set; } = "";
    public string PfxPassword { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public string Expires { get; set; } = "";
    public List<string> Hosts { get; set; } = [];
    public List<string> Ips { get; set; } = [];
}

public enum UpstreamMode { Smtp, SmtpOAuth2, Graph }
public enum UpstreamSecurity { None, StartTls, StartTlsWhenAvailable, SslOnConnect }

/// <summary>SASL mechanism for Mode "Smtp". Auto lets MailKit pick the strongest one the server offers.</summary>
public enum UpstreamAuth { Auto, Plain, Login, CramMd5, DigestMd5, Ntlm, ScramSha1, ScramSha256 }

public sealed class UpstreamConfig
{
    public UpstreamMode Mode { get; set; } = UpstreamMode.Smtp;
    public int TimeoutSeconds { get; set; } = 30;
    public SmtpUpstreamConfig Smtp { get; set; } = new();
    public SmtpOAuth2UpstreamConfig SmtpOAuth2 { get; set; } = new();
    public GraphUpstreamConfig Graph { get; set; } = new();
}

public sealed class SmtpUpstreamConfig
{
    public string Host { get; set; } = "smtp.example.com";
    public int Port { get; set; } = 587;
    public UpstreamSecurity Security { get; set; } = UpstreamSecurity.StartTls;
    public string Username { get; set; } = "relay@example.com";
    public string Password { get; set; } = "CHANGE_ME";
    public UpstreamAuth AuthMechanism { get; set; } = UpstreamAuth.Auto;
    public bool SkipCertificateValidation { get; set; }
}

public sealed class SmtpOAuth2UpstreamConfig
{
    public string Host { get; set; } = "smtp.office365.com";
    public int Port { get; set; } = 587;
    public string TenantId { get; set; } = "00000000-0000-0000-0000-000000000000";
    public string ClientId { get; set; } = "00000000-0000-0000-0000-000000000000";
    public string ClientSecret { get; set; } = "CHANGE_ME";
    public string SecretExpires { get; set; } = "2028-01-01";
    public string Mailbox { get; set; } = "relay@example.com";
}

public sealed class GraphUpstreamConfig
{
    public string TenantId { get; set; } = "00000000-0000-0000-0000-000000000000";
    public string ClientId { get; set; } = "00000000-0000-0000-0000-000000000000";
    public string ClientSecret { get; set; } = "CHANGE_ME";
    public string SecretExpires { get; set; } = "2028-01-01";
    public string Mailbox { get; set; } = "relay@example.com";
    public bool SaveToSentItems { get; set; }
}

public sealed class RewriteConfig
{
    public string FromAddress { get; set; } = "relay@example.com";
    public string FromDisplayName { get; set; } = "";
    public bool KeepOriginalDisplayName { get; set; } = true;
    public bool RewriteEnvelopeSender { get; set; } = true;
    public bool RewriteFromHeader { get; set; } = true;
    public bool OriginalFromToReplyTo { get; set; } = true;
    public bool PreserveExistingReplyTo { get; set; } = true;
    public bool RemoveSenderHeader { get; set; } = true;
    public bool AddMissingDate { get; set; } = true;
    public bool AddMissingMessageId { get; set; } = true;
    public bool NormalizeLineEndings { get; set; } = true;
}

public sealed class LoggingConfig
{
    public string Path { get; set; } = "logs";
    public int RetentionDays { get; set; } = 30;
    public string Level { get; set; } = "Debug";
    public bool LogProtocol { get; set; } = true;
    public bool LogCredentials { get; set; }
    public bool LogMessageHeaders { get; set; } = true;
    public bool LogMessageBodies { get; set; }
}
